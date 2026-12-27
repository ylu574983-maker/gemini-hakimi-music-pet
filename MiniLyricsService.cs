using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace HakimiPet;

public readonly record struct LyricWord(double StartMs, double EndMs, string Word);

public readonly record struct LyricLine(
    double StartMs,
    double EndMs,
    string Text,
    string? Translation = null,
    IReadOnlyList<LyricWord>? Words = null,
    bool IsBg = false,
    string? Romanization = null);

public sealed class MiniLyricDoc
{
    public string SongKey { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string SourceBadge { get; init; } = string.Empty;
    public bool HasWordTiming { get; init; }
    public List<LyricLine> Lines { get; init; } = [];
}

/// <summary>
/// 原版同级多源并发逐字歌词管线（纯只读，绝不写入原应用目录）：
/// Tier 0: 只读复用本机 %APPDATA%\AppleMusicLyrics\lyrics-cache 已校验逐字缓存
/// Tier 1: 修复版 Apple Music INetCache（通过 catalogId + resources.songs 匹配 ttml/ttmlLocalizations）
/// Tier 2: 并发竞速 AMLL-DB 逐字 TTML + 网易云 YRC 逐字/LRC 翻译 + QQ 音乐（严格 PickBestCandidate 打分）
/// Tier 3: LRCLIB（最后兜底，严格按时长+标题匹配）
/// 并支持 LRC [offset:±N] 标签解析与逐字级精准扫光计算。
/// </summary>
public sealed class MiniLyricsService : IDisposable
{
    private sealed record Candidate(string Source, string Id, string Title, string Artist, double DurationMs, string? SyncedLrc = null);

    private static readonly XNamespace NsTtm = "http://www.w3.org/ns/ttml#metadata";
    private static readonly XNamespace NsItunes = "http://music.apple.com/lyric-ttml-internal";
    private static readonly Regex LrcTagRegex = new(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex LrcOffsetRegex = new(@"^\s*\[offset\s*:\s*([+-]?\d+)\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex YrcLineRegex = new(@"^\[(\d+),(\d+)\](.*)$", RegexOptions.Compiled);
    private static readonly Regex YrcWordRegex = new(@"\((\d+),(\d+),\d+\)([^\(]*)", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex CleanRegex = new(@"[\p{P}\p{S}\s]+", RegexOptions.Compiled);
    private static readonly Regex FeatStripRegex = new(@"\s*[\(\[（【](?:feat\.?|ft\.?|with).*?[\)\]）】]\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, MiniLyricDoc> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _externalCatalogMap = new(StringComparer.OrdinalIgnoreCase);
    private bool _externalCatalogLoaded;

    public MiniLyricsService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5.5) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "HakimiMusicPet/1.0.2");
    }

    /// <summary>
    /// 只读读取本机 AppleMusicLyrics 已校准过的全局/单曲偏移（零写入）。
    /// </summary>
    public static bool TryReadExternalSongOffsetMs(string songKey, out int externalTotalOffsetMs)
    {
        externalTotalOffsetMs = 0;
        if (string.IsNullOrWhiteSpace(songKey)) return false;
        try
        {
            string cfgPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AppleMusicLyrics", "config.json");
            if (!File.Exists(cfgPath)) return false;

            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
            int globalOff = doc.RootElement.TryGetProperty("globalOffsetMs", out var gEl) && gEl.TryGetInt32(out int gv) ? gv : 0;
            if (doc.RootElement.TryGetProperty("songOffsetsMs", out var soEl) && soEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in soEl.EnumerateObject())
                {
                    if (string.Equals(prop.Name, songKey, StringComparison.OrdinalIgnoreCase) && prop.Value.TryGetInt32(out int sv))
                    {
                        externalTotalOffsetMs = globalOff + sv;
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    public async Task<MiniLyricDoc?> ResolveAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (_cache.TryGetValue(songKey, out var cached)) return cached;

        // Tier 0: 只读复用本机 AppleMusicLyrics 已校验的逐字歌词缓存（0ms 秒出）
        var extCached = await Task.Run(() => TryReadExternalLyricsCache(songKey), ct);
        if (extCached is { Lines.Count: >= 3 })
        {
            _cache[songKey] = extCached;
            return extCached;
        }

        // Tier 1: 真·Apple Music INetCache 本地 TTML（按 catalogId 匹配）
        var (appleDoc, catalogId) = await Task.Run(() => TryFindAppleINetCache(songKey, title, artist, durationMs), ct);
        if (appleDoc is { Lines.Count: >= 3, HasWordTiming: true })
        {
            _cache[songKey] = appleDoc;
            return appleDoc;
        }

        // Tier 2: 多源并发竞速（AMLL-DB 逐字 + 网易云 YRC/LRC + QQ 音乐）
        string query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        var earlyAmllTask = !string.IsNullOrWhiteSpace(catalogId)
            ? TryFetchAmllTtmlAsync("am-lyrics", catalogId!, songKey, ct)
            : Task.FromResult<MiniLyricDoc?>(null);
        var ncmSearchTask = SearchNetEaseAsync(query, title, ct);
        var qqSearchTask = SearchQQAsync(query, ct);

        await Task.WhenAll(ncmSearchTask, qqSearchTask);
        var bestNcm = PickBestCandidate(ncmSearchTask.Result, title, artist, durationMs);
        var bestQq = PickBestCandidate(qqSearchTask.Result, title, artist, durationMs);

        var ncmAmllTask = bestNcm != null
            ? TryFetchAmllTtmlAsync("ncm-lyrics", bestNcm.Id, songKey, ct)
            : Task.FromResult<MiniLyricDoc?>(null);
        var ncmFetchTask = bestNcm != null
            ? FetchNetEaseLyricsAsync(bestNcm.Id, songKey, ct)
            : Task.FromResult<MiniLyricDoc?>(null);
        var qqFetchTask = bestQq != null
            ? FetchQQLyricsAsync(bestQq.Id, songKey, ct)
            : Task.FromResult<MiniLyricDoc?>(null);

        await Task.WhenAll(earlyAmllTask, ncmAmllTask, ncmFetchTask, qqFetchTask);

        // 按质量择优：Apple官方逐字 > AMLL逐字 > 网易云YRC逐字 > Apple行级 > 网易云LRC(带翻译) > QQ > LRCLIB
        MiniLyricDoc? best = null;
        foreach (var cand in new[] { appleDoc, earlyAmllTask.Result, ncmAmllTask.Result, ncmFetchTask.Result, qqFetchTask.Result })
        {
            if (cand is not { Lines.Count: >= 2 }) continue;
            if (best == null || ScoreDoc(cand) > ScoreDoc(best))
                best = cand;
        }

        // 若仍无任何结果，用 LRCLIB 严格打分兜底
        if (best == null)
        {
            var lrcLib = await TryFetchLrcLibStrictAsync(songKey, title, artist, durationMs, ct);
            if (lrcLib is { Lines.Count: >= 2 })
                best = lrcLib;
        }

        if (best != null)
        {
            _cache[songKey] = best;
        }
        return best;
    }

    private static int ScoreDoc(MiniLyricDoc d)
    {
        int s = d.Source switch
        {
            "apple-cache" => d.HasWordTiming ? 100 : 72,
            "amll-db" => d.HasWordTiming ? 98 : 70,
            "netease" => d.HasWordTiming ? 92 : 66,
            "qq" => 58,
            "lrclib" => 44,
            _ => 10
        };
        if (d.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Translation))) s += 6;
        if (d.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Romanization))) s += 2;
        return s;
    }

    public static int GetActiveLineIndex(MiniLyricDoc? doc, double positionMs)
    {
        if (doc == null || doc.Lines.Count == 0) return -1;
        var lines = doc.Lines;
        int bestIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsBg) continue;
            if (lines[i].StartMs <= positionMs + 140)
                bestIdx = i;
            else
                break;
        }
        return bestIdx;
    }

    private static double EstimateVisualWidth(string s)
    {
        double w = 0;
        foreach (char c in s)
        {
            if (c >= 0x2E80) w += 1.85;            // 中日韩全角
            else if (char.IsWhiteSpace(c) || ".,'!;:|ilI`".Contains(c)) w += 0.48;
            else if (char.IsUpper(c) || c == 'm' || c == 'w') w += 1.15;
            else w += 0.95;
        }
        return Math.Max(0.4, w);
    }

    /// <summary>
    /// 逐字级精确扫光进度计算（按视觉字宽加权，解决中英混排扫光偏左滞后）。
    /// </summary>
    public static double ComputeLineSweepProgress(LyricLine line, double positionMs)
    {
        if (line.Words is { Count: > 1 } words)
        {
            double totalWidth = 0;
            double litWidth = 0;
            for (int i = 0; i < words.Count; i++)
            {
                var w = words[i];
                double vw = EstimateVisualWidth(w.Word);
                totalWidth += vw;
                if (positionMs >= w.EndMs)
                {
                    litWidth += vw;
                }
                else if (positionMs > w.StartMs)
                {
                    double dur = Math.Max(20.0, w.EndMs - w.StartMs);
                    litWidth += vw * Math.Clamp((positionMs - w.StartMs) / dur, 0.0, 1.0);
                }
            }
            return totalWidth > 0 ? Math.Clamp(litWidth / totalWidth, 0.0, 1.0) : 0.0;
        }

        double span = Math.Max(350.0, line.EndMs - line.StartMs);
        return Math.Clamp((positionMs - line.StartMs) / span, 0.0, 1.0);
    }

    // ==================== TIER 0: 只读复用 AppleMusicLyrics 磁盘缓存 ====================
    private static MiniLyricDoc? TryReadExternalLyricsCache(string songKey)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AppleMusicLyrics", "lyrics-cache");
            if (!Directory.Exists(dir)) return null;

            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                string raw;
                try { raw = File.ReadAllText(file); } catch { continue; }
                if (!raw.Contains("\"lines\"", StringComparison.OrdinalIgnoreCase)) continue;

                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                string sk = root.TryGetProperty("songKey", out var skEl) && skEl.ValueKind == JsonValueKind.String
                    ? skEl.GetString() ?? "" : "";
                if (!string.Equals(sk, songKey, StringComparison.OrdinalIgnoreCase)) continue;

                if (!root.TryGetProperty("lines", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                var lines = new List<LyricLine>();
                foreach (var item in arr.EnumerateArray())
                {
                    bool isBg = item.TryGetProperty("isBG", out var bgEl) && bgEl.ValueKind == JsonValueKind.True;
                    double st = item.TryGetProperty("startTime", out var stEl) && stEl.TryGetDouble(out var sv) ? sv : double.NaN;
                    double ed = item.TryGetProperty("endTime", out var edEl) && edEl.TryGetDouble(out var ev) ? ev : st + 3500;
                    string orig = item.TryGetProperty("original", out var oEl) && oEl.ValueKind == JsonValueKind.String ? (oEl.GetString() ?? "").Trim() : "";
                    string? trans = item.TryGetProperty("translatedLyric", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()?.Trim() : null;
                    string? roman = item.TryGetProperty("romanLyric", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()?.Trim() : null;
                    if (double.IsNaN(st) || string.IsNullOrWhiteSpace(orig)) continue;

                    List<LyricWord>? words = null;
                    if (item.TryGetProperty("words", out var wArr) && wArr.ValueKind == JsonValueKind.Array && wArr.GetArrayLength() > 1)
                    {
                        words = [];
                        foreach (var wEl in wArr.EnumerateArray())
                        {
                            double ws = wEl.TryGetProperty("startTime", out var wsE) && wsE.TryGetDouble(out var wsv) ? wsv : st;
                            double we = wEl.TryGetProperty("endTime", out var weE) && weE.TryGetDouble(out var wev) ? wev : ed;
                            string wt = wEl.TryGetProperty("word", out var wtE) && wtE.ValueKind == JsonValueKind.String ? wtE.GetString() ?? "" : "";
                            if (wt.Length > 0) words.Add(new LyricWord(ws, Math.Max(ws + 10, we), wt));
                        }
                    }
                    lines.Add(new LyricLine(
                        st,
                        Math.Max(st + 250, ed),
                        orig,
                        string.IsNullOrWhiteSpace(trans) ? null : trans,
                        words,
                        isBg,
                        string.IsNullOrWhiteSpace(roman) ? null : roman));
                }
                if (lines.Count < 3) continue;
                lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
                string src = root.TryGetProperty("primarySource", out var psEl) && psEl.ValueKind == JsonValueKind.String ? psEl.GetString() ?? "amll-db" : "amll-db";
                bool hasWord = lines.Any(l => l.Words is { Count: > 1 });
                return new MiniLyricDoc
                {
                    SongKey = songKey,
                    Source = src,
                    SourceBadge = MakeBadge(src, hasWord) + "(缓存)",
                    HasWordTiming = hasWord,
                    Lines = lines
                };
            }
        }
        catch { }
        return null;
    }

    // ==================== TIER 1: 修复版 Apple Music INetCache 匹配 ====================
    private (MiniLyricDoc? Doc, string? CatalogId) TryFindAppleINetCache(string songKey, string title, string artist, double durationMs)
    {
        EnsureExternalCatalogLoaded();
        string? knownId = _externalCatalogMap.TryGetValue(songKey, out var mapped) ? mapped : null;

        try
        {
            string pkgsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(pkgsDir)) return (null, knownId);

            var metaMap = new Dictionary<string, (string Title, string Artist, double DurMs)>(StringComparer.OrdinalIgnoreCase);
            var lyricFiles = new List<(string Id, string Ttml, bool IsSyllable, DateTime LastWrite)>();

            foreach (var pkg in Directory.EnumerateDirectories(pkgsDir, "AppleInc.AppleMusicWin*"))
            {
                string inet = Path.Combine(pkg, "AC", "INetCache");
                if (!Directory.Exists(inet)) continue;

                foreach (var file in Directory.EnumerateFiles(inet, "*.json", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    FileInfo fi;
                    try { fi = new FileInfo(file); } catch { continue; }
                    if (fi.Length < 100 || fi.Length > 3 * 1024 * 1024) continue;

                    bool isLyric = name.Contains("lyric", StringComparison.OrdinalIgnoreCase) || name.Contains("ttml", StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var doc = JsonDocument.Parse(fs);
                        var root = doc.RootElement;

                        if (isLyric && root.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array && dataArr.GetArrayLength() > 0)
                        {
                            var first = dataArr[0];
                            if (!first.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object) continue;
                            string? id = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                            string? ttml = attrs.TryGetProperty("ttmlLocalizations", out var tl) && tl.ValueKind == JsonValueKind.String ? tl.GetString()
                                : attrs.TryGetProperty("ttml", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
                            if (string.IsNullOrWhiteSpace(ttml)) continue;
                            if (string.IsNullOrWhiteSpace(id) && attrs.TryGetProperty("playParams", out var pp) && pp.TryGetProperty("catalogId", out var cid) && cid.ValueKind == JsonValueKind.String)
                                id = cid.GetString();
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                bool isSyl = name.Contains("syllable", StringComparison.OrdinalIgnoreCase) || ttml.Contains("itunes:timing=\"Word\"", StringComparison.OrdinalIgnoreCase);
                                lyricFiles.Add((id!, ttml, isSyl, fi.LastWriteTimeUtc));
                            }
                        }
                        else if (!isLyric && root.TryGetProperty("resources", out var res) && res.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in songs.EnumerateObject())
                            {
                                if (!prop.Value.TryGetProperty("attributes", out var attr)) continue;
                                string t = attr.TryGetProperty("name", out var nE) && nE.ValueKind == JsonValueKind.String ? nE.GetString() ?? "" : "";
                                string a = attr.TryGetProperty("artistName", out var aE) && aE.ValueKind == JsonValueKind.String ? aE.GetString() ?? "" : "";
                                double d = attr.TryGetProperty("durationInMillis", out var dE) && dE.TryGetDouble(out var dv) ? dv : 0;
                                if (!string.IsNullOrWhiteSpace(t)) metaMap[prop.Name] = (t, a, d);
                            }
                        }
                    }
                    catch { }
                }
            }

            // 查找匹配的 catalogId
            string? matchedId = knownId;
            if (string.IsNullOrWhiteSpace(matchedId))
            {
                string ct = CleanMatch(title);
                string ca = CleanMatch(artist);
                foreach (var kv in metaMap)
                {
                    if (CleanMatch(kv.Value.Title) != ct) continue;
                    if (!string.IsNullOrEmpty(ca) && !CleanMatch(kv.Value.Artist).Contains(ca, StringComparison.OrdinalIgnoreCase) && !ca.Contains(CleanMatch(kv.Value.Artist), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (durationMs > 1000 && kv.Value.DurMs > 1000 && Math.Abs(kv.Value.DurMs - durationMs) > 6000)
                        continue;
                    matchedId = kv.Key;
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(matchedId))
            {
                var bestEntry = lyricFiles
                    .Where(e => string.Equals(e.Id, matchedId, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.IsSyllable)
                    .ThenByDescending(e => e.Ttml.Length)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(bestEntry.Ttml))
                {
                    var parsed = ParseTtmlRich(bestEntry.Ttml, songKey, "apple-cache");
                    if (parsed is { Lines.Count: >= 3 })
                        return (parsed, matchedId);
                }
            }
            return (null, matchedId);
        }
        catch { return (null, knownId); }
    }

    private void EnsureExternalCatalogLoaded()
    {
        if (_externalCatalogLoaded) return;
        _externalCatalogLoaded = true;
        try
        {
            string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppleMusicLyrics", "catalog-cache.json");
            if (!File.Exists(p)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(p));
            if (doc.RootElement.TryGetProperty("songKeyToCatalogId", out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in map.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        _externalCatalogMap[prop.Name] = prop.Value.GetString()!;
                }
            }
        }
        catch { }
    }

    // ==================== TIER 2: AMLL-DB / 网易云 YRC / QQ 音乐 ====================
    private async Task<MiniLyricDoc?> TryFetchAmllTtmlAsync(string folder, string id, string songKey, CancellationToken ct)
    {
        string[] urls =
        [
            $"https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/{folder}/{id}.ttml",
            $"https://raw.githubusercontent.com/amll-dev/amll-ttml-db/refs/heads/main/{folder}/{id}.ttml"
        ];
        foreach (var url in urls)
        {
            try
            {
                using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tCts.CancelAfter(TimeSpan.FromSeconds(3.5));
                using var resp = await _http.GetAsync(url, tCts.Token);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
                if (!resp.IsSuccessStatusCode) continue;
                string xml = await resp.Content.ReadAsStringAsync(tCts.Token);
                if (!xml.Contains("<tt", StringComparison.OrdinalIgnoreCase)) continue;
                var parsed = ParseTtmlRich(xml, songKey, "amll-db");
                if (parsed is { Lines.Count: >= 3 }) return parsed;
            }
            catch { }
        }
        return null;
    }

    private async Task<List<Candidate>> SearchNetEaseAsync(string query, string rawTitle, CancellationToken ct)
    {
        var list = await SearchNetEaseOnceAsync(query, ct);
        if (list.Count > 0) return list;
        string cleaned = FeatStripRegex.Replace(rawTitle, " ").Trim();
        if (!string.IsNullOrEmpty(cleaned) && !string.Equals(cleaned, rawTitle, StringComparison.OrdinalIgnoreCase))
            return await SearchNetEaseOnceAsync(cleaned, ct);
        return list;
    }

    private async Task<List<Candidate>> SearchNetEaseOnceAsync(string query, CancellationToken ct)
    {
        var res = new List<Candidate>();
        try
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&offset=0&total=true&limit=8");
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");
            using var resp = await _http.SendAsync(req, tCts.Token);
            if (!resp.IsSuccessStatusCode) return res;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(tCts.Token));
            if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array)
                return res;
            foreach (var s in songs.EnumerateArray())
            {
                string id = s.TryGetProperty("id", out var iE) ? iE.GetRawText().Trim('"') : "";
                string t = s.TryGetProperty("name", out var nE) && nE.ValueKind == JsonValueKind.String ? nE.GetString() ?? "" : "";
                double dur = s.TryGetProperty("duration", out var dE) && dE.TryGetDouble(out var dv) ? dv : 0;
                string art = "";
                if (s.TryGetProperty("artists", out var aA) && aA.ValueKind == JsonValueKind.Array)
                    art = string.Join(", ", aA.EnumerateArray().Select(x => x.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrEmpty(id)) res.Add(new Candidate("netease", id, t, art, dur));
            }
        }
        catch { }
        return res;
    }

    private async Task<MiniLyricDoc?> FetchNetEaseLyricsAsync(string songId, string songKey, CancellationToken ct)
    {
        try
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://music.163.com/api/song/lyric?id={Uri.EscapeDataString(songId)}&lv=1&kv=1&tv=1&rv=1&yv=1");
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");
            using var resp = await _http.SendAsync(req, tCts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(tCts.Token));
            string? yrc = GetNestedString(doc.RootElement, "yrc", "lyric");
            string? lrc = GetNestedString(doc.RootElement, "lrc", "lyric");
            string? trans = GetNestedString(doc.RootElement, "tlyric", "lyric");
            string? roma = GetNestedString(doc.RootElement, "romalrc", "lyric");

            if (!string.IsNullOrWhiteSpace(yrc))
            {
                var yLines = ParseYrc(yrc!, trans, roma);
                if (yLines.Count >= 2)
                    return new MiniLyricDoc { SongKey = songKey, Source = "netease", SourceBadge = "网易云逐字", HasWordTiming = true, Lines = yLines };
            }
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                var lLines = ParseLrc(lrc!, trans, roma);
                if (lLines.Count >= 2)
                    return new MiniLyricDoc { SongKey = songKey, Source = "netease", SourceBadge = "网易云", HasWordTiming = false, Lines = lLines };
            }
        }
        catch { }
        return null;
    }

    private async Task<List<Candidate>> SearchQQAsync(string query, CancellationToken ct)
    {
        var res = new List<Candidate>();
        try
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?w={Uri.EscapeDataString(query)}&p=1&n=6&format=json");
            req.Headers.Referrer = new Uri("https://y.qq.com/");
            using var resp = await _http.SendAsync(req, tCts.Token);
            if (!resp.IsSuccessStatusCode) return res;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(tCts.Token));
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("song", out var song) || !song.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                return res;
            foreach (var s in list.EnumerateArray())
            {
                string mid = s.TryGetProperty("songmid", out var mE) && mE.ValueKind == JsonValueKind.String ? mE.GetString() ?? "" : "";
                string t = s.TryGetProperty("songname", out var nE) && nE.ValueKind == JsonValueKind.String ? nE.GetString() ?? "" : "";
                double dur = s.TryGetProperty("interval", out var dE) && dE.TryGetDouble(out var dv) ? dv * 1000.0 : 0;
                string art = "";
                if (s.TryGetProperty("singer", out var sA) && sA.ValueKind == JsonValueKind.Array)
                    art = string.Join(", ", sA.EnumerateArray().Select(x => x.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrEmpty(mid)) res.Add(new Candidate("qq", mid, t, art, dur));
            }
        }
        catch { }
        return res;
    }

    private async Task<MiniLyricDoc?> FetchQQLyricsAsync(string songMid, string songKey, CancellationToken ct)
    {
        try
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(songMid)}&format=json&nobase64=0");
            req.Headers.Referrer = new Uri("https://y.qq.com/");
            using var resp = await _http.SendAsync(req, tCts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(tCts.Token));
            string? lrcB64 = doc.RootElement.TryGetProperty("lyric", out var lE) && lE.ValueKind == JsonValueKind.String ? lE.GetString() : null;
            string? trB64 = doc.RootElement.TryGetProperty("trans", out var tE) && tE.ValueKind == JsonValueKind.String ? tE.GetString() : null;
            string? lrc = DecodeBase64Safe(lrcB64);
            string? tr = DecodeBase64Safe(trB64);
            if (string.IsNullOrWhiteSpace(lrc)) return null;
            var lines = ParseLrc(lrc!, tr);
            if (lines.Count >= 2)
                return new MiniLyricDoc { SongKey = songKey, Source = "qq", SourceBadge = "QQ音乐", HasWordTiming = false, Lines = lines };
        }
        catch { }
        return null;
    }

    private async Task<MiniLyricDoc?> TryFetchLrcLibStrictAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        try
        {
            string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (durationMs > 1000) url += $"&duration={(int)Math.Round(durationMs / 1000.0)}";
            using var resp = await _http.GetAsync(url, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String)
                {
                    string? lrc = sl.GetString();
                    if (!string.IsNullOrWhiteSpace(lrc))
                    {
                        var lines = ParseLrc(lrc!, null);
                        if (lines.Count >= 3)
                            return new MiniLyricDoc { SongKey = songKey, Source = "lrclib", SourceBadge = "LRCLIB", HasWordTiming = false, Lines = lines };
                    }
                }
            }

            string q = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
            using var sResp = await _http.GetAsync($"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}", ct);
            if (!sResp.IsSuccessStatusCode) return null;
            using var arrDoc = JsonDocument.Parse(await sResp.Content.ReadAsStringAsync(ct));
            if (arrDoc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var cands = new List<Candidate>();
            int idx = 0;
            foreach (var el in arrDoc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("syncedLyrics", out var sl) || sl.ValueKind != JsonValueKind.String) continue;
                string? lrc = sl.GetString();
                if (string.IsNullOrWhiteSpace(lrc)) continue;
                string t = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
                string a = el.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "";
                double dur = el.TryGetProperty("duration", out var dE) && dE.TryGetDouble(out var dv) ? dv * 1000.0 : 0;
                cands.Add(new Candidate("lrclib", (idx++).ToString(), t, a, dur, lrc));
            }
            var best = PickBestCandidate(cands, title, artist, durationMs);
            if (best?.SyncedLrc != null)
            {
                var lines = ParseLrc(best.SyncedLrc, null);
                if (lines.Count >= 3)
                    return new MiniLyricDoc { SongKey = songKey, Source = "lrclib", SourceBadge = "LRCLIB", HasWordTiming = false, Lines = lines };
            }
        }
        catch { }
        return null;
    }

    // ==================== 候选综合打分（移植自 OnlineLyricsService.PickBestCandidate） ====================
    private static Candidate? PickBestCandidate(List<Candidate> candidates, string title, string artist, double targetDurationMs, double strictTolMs = 3000)
    {
        if (candidates.Count == 0) return null;
        string cleanT = CleanMatch(title);
        string cleanA = CleanMatch(artist);
        bool targetIsInst = IsInstrumental(title);

        Candidate? best = null;
        double bestScore = double.NegativeInfinity;
        foreach (var c in candidates)
        {
            if (IsInstrumental(c.Title) && !targetIsInst) continue;
            double score = 0;
            string ct = CleanMatch(c.Title);
            string ca = CleanMatch(c.Artist);
            bool exactTitle = ct == cleanT;
            if (exactTitle) score += 60;
            else if (ct.Contains(cleanT) || cleanT.Contains(ct)) score += 28;
            else score -= 40;

            if (targetDurationMs > 1000 && c.DurationMs > 1000)
            {
                double diff = Math.Abs(c.DurationMs - targetDurationMs);
                if (diff > 12000) continue;
                if (diff <= strictTolMs) score += 45 + (strictTolMs - diff) / 100.0;
                else if (exactTitle) score += Math.Max(5, 25 - (diff - strictTolMs) / 400.0);
                else continue;
            }

            if (!string.IsNullOrEmpty(cleanA))
            {
                if (ca == cleanA) score += 45;
                else if (ca.Contains(cleanA) || cleanA.Contains(ca)) score += 22;
            }

            if (score > bestScore) { bestScore = score; best = c; }
        }
        if (bestScore >= 40 && best != null) return best;
        return targetDurationMs > 0 ? PickBestCandidate(candidates, title, artist, 0, strictTolMs) : null;
    }

    // ==================== 解析器：TTML / YRC / LRC（含 [offset:±N]） ====================
    private static MiniLyricDoc? ParseTtmlRich(string xmlText, string songKey, string source)
    {
        try
        {
            var xml = XDocument.Parse(xmlText, LoadOptions.PreserveWhitespace);
            var root = xml.Root;
            if (root == null) return null;
            bool isWord = string.Equals(root.Attribute(NsItunes + "timing")?.Value, "Word", StringComparison.OrdinalIgnoreCase);

            var keyedTrans = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keyedRoman = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var itunesMeta = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "iTunesMetadata");
            if (itunesMeta != null)
            {
                var transNode = itunesMeta.Descendants().Where(e => e.Name.LocalName == "translation")
                    .OrderByDescending(n =>
                    {
                        string lang = (n.Attribute(XNamespace.Xml + "lang")?.Value ?? n.Attribute("lang")?.Value ?? "").ToLowerInvariant();
                        return lang.StartsWith("zh-hans") || lang == "zh-cn" ? 3 : lang.StartsWith("zh") ? 2 : 0;
                    }).FirstOrDefault();
                if (transNode != null)
                {
                    foreach (var te in transNode.Elements().Where(e => e.Name.LocalName == "text"))
                    {
                        string? k = te.Attribute("for")?.Value;
                        if (string.IsNullOrWhiteSpace(k)) continue;
                        string main = string.Concat(te.Nodes().Where(n => n is XText || (n is XElement xe && (xe.Attribute(NsTtm + "role")?.Value ?? xe.Attribute("role")?.Value) != "x-bg")).Select(n => n is XText xt ? xt.Value : ((XElement)n).Value));
                        main = MultiSpaceRegex.Replace(main, " ").Trim();
                        if (!string.IsNullOrWhiteSpace(main)) keyedTrans[k] = main;
                    }
                }

                var romaNode = itunesMeta.Descendants().FirstOrDefault(e => e.Name.LocalName == "transliteration");
                if (romaNode != null)
                {
                    foreach (var re in romaNode.Elements().Where(e => e.Name.LocalName == "text"))
                    {
                        string? k = re.Attribute("for")?.Value;
                        if (string.IsNullOrWhiteSpace(k)) continue;
                        string main = string.Concat(re.Nodes().Where(n => n is XText || (n is XElement xe && (xe.Attribute(NsTtm + "role")?.Value ?? xe.Attribute("role")?.Value) != "x-bg")).Select(n => n is XText xt ? xt.Value : ((XElement)n).Value));
                        main = MultiSpaceRegex.Replace(main, " ").Trim();
                        if (!string.IsNullOrWhiteSpace(main)) keyedRoman[k] = main;
                    }
                }
            }

            var body = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "body");
            if (body == null) return null;

            var lines = new List<LyricLine>();
            int autoIdx = 1;
            foreach (var p in body.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                double startMs = ParseTtmlTimeMs(p.Attribute("begin")?.Value);
                double endMs = ParseTtmlTimeMs(p.Attribute("end")?.Value);
                if (double.IsNaN(startMs)) continue;

                string key = p.Attribute(NsItunes + "key")?.Value ?? $"L{autoIdx}";
                autoIdx++;

                var words = new List<LyricWord>();
                var textSb = new StringBuilder();
                string? inlineTrans = null;
                string? inlineRoman = null;
                foreach (var node in p.Nodes())
                {
                    if (node is XText xt)
                    {
                        textSb.Append(xt.Value);
                    }
                    else if (node is XElement el && el.Name.LocalName == "span")
                    {
                        string role = el.Attribute(NsTtm + "role")?.Value ?? el.Attribute("role")?.Value ?? "";
                        if (role.Equals("x-bg", StringComparison.OrdinalIgnoreCase)) continue;
                        if (role.Equals("x-translation", StringComparison.OrdinalIgnoreCase))
                        {
                            inlineTrans = MultiSpaceRegex.Replace(el.Value, " ").Trim();
                            continue;
                        }
                        if (role.Equals("x-roman", StringComparison.OrdinalIgnoreCase))
                        {
                            inlineRoman = MultiSpaceRegex.Replace(el.Value, " ").Trim();
                            continue;
                        }
                        double ws = ParseTtmlTimeMs(el.Attribute("begin")?.Value);
                        double we = ParseTtmlTimeMs(el.Attribute("end")?.Value);
                        string wt = el.Value;
                        if (!string.IsNullOrEmpty(wt))
                        {
                            textSb.Append(wt);
                            if (!double.IsNaN(ws))
                                words.Add(new LyricWord(ws, double.IsNaN(we) ? ws + 220 : Math.Max(ws + 10, we), wt));
                        }
                    }
                }
                string orig = MultiSpaceRegex.Replace(textSb.ToString(), " ").Trim();
                if (string.IsNullOrWhiteSpace(orig)) continue;
                if (double.IsNaN(endMs) || endMs <= startMs)
                    endMs = words.Count > 0 ? words[^1].EndMs : startMs + 3800;

                string? trans = inlineTrans ?? (keyedTrans.TryGetValue(key, out var kt) ? kt : null);
                string? roman = inlineRoman ?? (keyedRoman.TryGetValue(key, out var kr) ? kr : null);
                lines.Add(new LyricLine(
                    startMs,
                    Math.Max(startMs + 250, endMs),
                    orig,
                    string.IsNullOrWhiteSpace(trans) ? null : trans,
                    words.Count > 1 ? words : null,
                    false,
                    string.IsNullOrWhiteSpace(roman) ? null : roman));
            }
            lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            // 补全缺失结束时间（仅参考非 BG 主行）
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].EndMs <= lines[i].StartMs + 50 && i + 1 < lines.Count)
                    lines[i] = lines[i] with { EndMs = Math.Max(lines[i].StartMs + 500, lines[i + 1].StartMs) };
            }
            bool hasWord = isWord || lines.Any(l => l.Words is { Count: > 1 });
            return new MiniLyricDoc
            {
                SongKey = songKey,
                Source = source,
                SourceBadge = MakeBadge(source, hasWord),
                HasWordTiming = hasWord,
                Lines = lines
            };
        }
        catch { return null; }
    }

    private static List<LyricLine> ParseYrc(string yrc, string? transLrc, string? romaLrc = null)
    {
        var transMap = BuildTranslationMap(transLrc);
        var romaMap = BuildTranslationMap(romaLrc);
        var result = new List<LyricLine>();
        foreach (var raw in yrc.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = YrcLineRegex.Match(raw.Trim());
            if (!m.Success) continue;
            if (!double.TryParse(m.Groups[1].Value, out double ls) || !double.TryParse(m.Groups[2].Value, out double dur)) continue;
            string body = m.Groups[3].Value;
            var words = new List<LyricWord>();
            var sb = new StringBuilder();
            foreach (Match wm in YrcWordRegex.Matches(body))
            {
                if (!double.TryParse(wm.Groups[1].Value, out double ws) || !double.TryParse(wm.Groups[2].Value, out double wd)) continue;
                string txt = wm.Groups[3].Value;
                if (txt.Length == 0) continue;
                sb.Append(txt);
                words.Add(new LyricWord(ws, ws + Math.Max(10, wd), txt));
            }
            string orig = MultiSpaceRegex.Replace(sb.ToString(), " ").Trim();
            if (string.IsNullOrWhiteSpace(orig) || IsCreditLine(orig)) continue;
            result.Add(new LyricLine(
                ls,
                ls + Math.Max(300, dur),
                orig,
                LookupTrans(transMap, ls, orig),
                words.Count > 1 ? words : null,
                false,
                LookupTrans(romaMap, ls, orig)));
        }
        result.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return result;
    }

    public static List<LyricLine> ParseLrc(string mainLrc, string? transLrc, string? romaLrc = null)
    {
        var rawMain = ParseRawTimedLines(mainLrc);
        if (rawMain.Count == 0) return [];
        var transMap = BuildTranslationMap(transLrc);
        var romaMap = BuildTranslationMap(romaLrc);
        var result = new List<LyricLine>(rawMain.Count);
        for (int i = 0; i < rawMain.Count; i++)
        {
            var (startMs, text) = rawMain[i];
            if (string.IsNullOrWhiteSpace(text)) continue;
            double endMs = i + 1 < rawMain.Count ? Math.Max(startMs + 600, rawMain[i + 1].Ms) : startMs + 4500;
            result.Add(new LyricLine(
                startMs,
                endMs,
                text,
                LookupTrans(transMap, startMs, text),
                null,
                false,
                LookupTrans(romaMap, startMs, text)));
        }
        return result;
    }

    private static Dictionary<long, string>? BuildTranslationMap(string? transLrc)
    {
        if (string.IsNullOrWhiteSpace(transLrc)) return null;
        var map = new Dictionary<long, string>();
        foreach (var (ms, txt) in ParseRawTimedLines(transLrc))
        {
            long bucket = (long)Math.Round(ms / 250.0);
            if (!map.ContainsKey(bucket) && !string.IsNullOrWhiteSpace(txt)) map[bucket] = txt;
        }
        return map;
    }

    private static string? LookupTrans(Dictionary<long, string>? map, double ms, string orig)
    {
        if (map == null) return null;
        long b = (long)Math.Round(ms / 250.0);
        if (map.TryGetValue(b, out var tv) || map.TryGetValue(b - 1, out tv) || map.TryGetValue(b + 1, out tv))
            return !string.Equals(tv, orig, StringComparison.OrdinalIgnoreCase) ? tv : null;
        return null;
    }

    private static List<(double Ms, string Text)> ParseRawTimedLines(string lrc)
    {
        double globalOffsetMs = 0;
        var list = new List<(double Ms, string Text)>();
        foreach (var rawLine in lrc.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var om = LrcOffsetRegex.Match(rawLine);
            if (om.Success && double.TryParse(om.Groups[1].Value, out double offVal))
            {
                // LRC 标准：正值 [offset:+500] 表示歌词提前显示 500ms
                globalOffsetMs = offVal;
                continue;
            }
            var matches = LrcTagRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = MultiSpaceRegex.Replace(LrcTagRegex.Replace(rawLine, string.Empty), " ").Trim();
            if (string.IsNullOrWhiteSpace(text) || IsCreditLine(text)) continue;

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int min) || !int.TryParse(m.Groups[2].Value, out int sec)) continue;
                double ms = (min * 60 + sec) * 1000.0;
                if (m.Groups[3].Success && double.TryParse(m.Groups[3].Value, out double fv))
                {
                    string frac = m.Groups[3].Value;
                    ms += frac.Length == 1 ? fv * 100 : frac.Length == 2 ? fv * 10 : fv;
                }
                list.Add((Math.Max(0, ms - globalOffsetMs), text));
            }
        }
        list.Sort((a, b) => a.Ms.CompareTo(b.Ms));
        return list;
    }

    private static double ParseTtmlTimeMs(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return double.NaN;
        s = s.Trim();
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double msVal))
            return msVal;
        if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sVal))
            return sVal * 1000.0;
        var parts = s.Split(':');
        if (parts.Length == 3 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m) && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            return (h * 3600 + m * 60 + sec) * 1000.0;
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double m2) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double s2))
            return (m2 * 60 + s2) * 1000.0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double raw) ? raw * 1000.0 : double.NaN;
    }

    private static bool IsCreditLine(string text) =>
        text.StartsWith("作词") || text.StartsWith("作曲") || text.StartsWith("编曲") || text.StartsWith("制作人")
        || text.StartsWith("混音") || text.StartsWith("母带");

    private static bool IsInstrumental(string s) =>
        s.Contains("instrumental", StringComparison.OrdinalIgnoreCase)
        || s.Contains("off vocal", StringComparison.OrdinalIgnoreCase)
        || s.Contains("伴奏", StringComparison.OrdinalIgnoreCase);

    private static string MakeBadge(string src, bool hasWord) => src switch
    {
        "apple-cache" => hasWord ? "Apple逐字" : "Apple官方",
        "amll-db" => hasWord ? "AMLL逐字" : "AMLL",
        "netease" => hasWord ? "网易云逐字" : "网易云",
        "qq" => "QQ音乐",
        "lrclib" => "LRCLIB",
        _ => src
    };

    private static string CleanMatch(string s) =>
        string.IsNullOrWhiteSpace(s) ? string.Empty : CleanRegex.Replace(s.Trim().ToLowerInvariant(), "");

    private static string? GetNestedString(JsonElement root, string objName, string propName) =>
        root.TryGetProperty(objName, out var obj) && obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propName, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() : null;

    private static string? DecodeBase64Safe(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Replace("&apos;", "'").Replace("&quot;", "\"").Replace("&amp;", "&"); }
        catch { return null; }
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
