using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace HakimiPet;

public readonly record struct LyricLine(double StartMs, double EndMs, string Text, string? Translation = null);

public sealed class MiniLyricDoc
{
    public string SongKey { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public List<LyricLine> Lines { get; init; } = [];
}

/// <summary>
/// 轻量级三级实时歌词引擎（纯只读、零写入原桌面歌词目录）：
/// Tier 1: Apple Music INetCache 本地 TTML 歌词只读匹配
/// Tier 2: LRCLIB 免费公开 API
/// Tier 3: 网易云公开 API（含 tlyric 中文翻译对齐）
/// </summary>
public sealed class MiniLyricsService : IDisposable
{
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, MiniLyricDoc?> _cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex LrcTagRegex = new(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    public MiniLyricsService()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5.5)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "HakimiMusicPet/1.0");
    }

    public async Task<MiniLyricDoc?> ResolveAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (_cache.TryGetValue(songKey, out var cached) && cached != null)
            return cached;

        // Tier 1: 本地只读扫 Apple Music INetCache 中近期写入的 TTML 歌词
        var localDoc = await Task.Run(() => TryReadAppleCacheTtml(songKey, title, artist), ct);
        if (localDoc is { Lines.Count: >= 3 })
        {
            _cache[songKey] = localDoc;
            return localDoc;
        }

        // Tier 2: LRCLIB
        var lrcLib = await TryFetchLrcLibAsync(songKey, title, artist, durationMs, ct);
        if (lrcLib is { Lines.Count: >= 3 })
        {
            _cache[songKey] = lrcLib;
            return lrcLib;
        }

        // Tier 3: 网易云公开歌词（中文 / 日文动画歌超准）
        var neDoc = await TryFetchNetEaseAsync(songKey, title, artist, durationMs, ct);
        if (neDoc is { Lines.Count: >= 2 })
        {
            _cache[songKey] = neDoc;
            return neDoc;
        }

        return null;
    }

    public static int GetActiveLineIndex(MiniLyricDoc? doc, double positionMs)
    {
        if (doc == null || doc.Lines.Count == 0) return -1;
        var lines = doc.Lines;
        if (positionMs < lines[0].StartMs - 150) return -1;

        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (lines[mid].StartMs <= positionMs + 80)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    private MiniLyricDoc? TryReadAppleCacheTtml(string songKey, string title, string artist)
    {
        try
        {
            string pkgsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(pkgsDir)) return null;

            string normTitle = CleanMatchToken(title);
            if (normTitle.Length < 2) return null;

            foreach (var pkg in Directory.EnumerateDirectories(pkgsDir, "AppleInc.AppleMusicWin*"))
            {
                string inet = Path.Combine(pkg, "AC", "INetCache");
                if (!Directory.Exists(inet)) continue;

                var recentFiles = Directory.EnumerateFiles(inet, "*.json", SearchOption.AllDirectories)
                    .Select(p => { try { return new FileInfo(p); } catch { return null; } })
                    .Where(f => f != null && f.Length > 200 && f.Length < 512 * 1024 && (DateTime.UtcNow - f.LastWriteTimeUtc).TotalDays < 7)
                    .OrderByDescending(f => f!.LastWriteTimeUtc)
                    .Take(60);

                foreach (var fi in recentFiles)
                {
                    if (fi == null) continue;
                    string raw;
                    try { raw = File.ReadAllText(fi.FullName); } catch { continue; }
                    if (!raw.Contains("ttml", StringComparison.OrdinalIgnoreCase) && !raw.Contains("<tt", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? ttml = ExtractTtmlFromJson(raw, out string? metaTitle);
                    if (string.IsNullOrEmpty(ttml)) continue;

                    // 简单标题校验避免错配其他缓存歌曲
                    bool matched = !string.IsNullOrEmpty(metaTitle)
                        && CleanMatchToken(metaTitle).Contains(normTitle, StringComparison.OrdinalIgnoreCase);
                    if (!matched) continue;

                    var lines = ParseTtml(ttml);
                    if (lines.Count >= 3)
                    {
                        return new MiniLyricDoc { SongKey = songKey, Source = "apple-cache", Lines = lines };
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string? ExtractTtmlFromJson(string json, out string? title)
    {
        title = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
                return null;
            var item = data[0];
            if (!item.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
                return null;
            if (attrs.TryGetProperty("ttml", out var ttmlEl) && ttmlEl.ValueKind == JsonValueKind.String)
            {
                if (attrs.TryGetProperty("songName", out var sn) && sn.ValueKind == JsonValueKind.String)
                    title = sn.GetString();
                return ttmlEl.GetString();
            }
        }
        catch { }
        return null;
    }

    private async Task<MiniLyricDoc?> TryFetchLrcLibAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        try
        {
            string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (durationMs > 1000) url += $"&duration={(int)Math.Round(durationMs / 1000.0)}";

            using var resp = await _http.GetAsync(url, ct);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                var doc = ParseLrcLibSingle(json, songKey);
                if (doc != null) return doc;
            }

            // 回退 search 接口，按歌曲时长差值择优匹配原版（防止误命中 Live 或前奏长度不同的翻唱版）
            string q = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
            using var sResp = await _http.GetAsync($"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}", ct);
            if (!sResp.IsSuccessStatusCode) return null;
            string sJson = await sResp.Content.ReadAsStringAsync(ct);
            using var arrDoc = JsonDocument.Parse(sJson);
            if (arrDoc.RootElement.ValueKind != JsonValueKind.Array) return null;

            string? bestLrc = null;
            double bestDiff = double.MaxValue;
            foreach (var el in arrDoc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("syncedLyrics", out var sl) || sl.ValueKind != JsonValueKind.String)
                    continue;
                string? lrc = sl.GetString();
                if (string.IsNullOrWhiteSpace(lrc)) continue;

                double candDurMs = el.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? dv * 1000.0 : 0;
                double diff = (durationMs > 1000 && candDurMs > 1000) ? Math.Abs(candDurMs - durationMs) : 0;
                if (bestLrc == null || diff < bestDiff)
                {
                    bestLrc = lrc;
                    bestDiff = diff;
                }
            }
            if (!string.IsNullOrWhiteSpace(bestLrc) && (durationMs <= 1000 || bestDiff <= 15000))
            {
                var lines = ParseLrc(bestLrc, null);
                if (lines.Count >= 3)
                    return new MiniLyricDoc { SongKey = songKey, Source = "lrclib", Lines = lines };
            }
        }
        catch { }
        return null;
    }

    private static MiniLyricDoc? ParseLrcLibSingle(string json, string songKey)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String)
            {
                string? lrc = sl.GetString();
                if (!string.IsNullOrWhiteSpace(lrc))
                {
                    var lines = ParseLrc(lrc, null);
                    if (lines.Count >= 3)
                        return new MiniLyricDoc { SongKey = songKey, Source = "lrclib", Lines = lines };
                }
            }
        }
        catch { }
        return null;
    }

    private static readonly Regex FeatStripRegex = new(@"\s*[\(\[（【](?:feat\.?|ft\.?|with).*?[\)\]）】]\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private async Task<MiniLyricDoc?> TryFetchNetEaseAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        var doc = await TryFetchNetEaseOnceAsync(songKey, title, artist, durationMs, ct);
        if (doc != null) return doc;
        string cleaned = FeatStripRegex.Replace(title, " ").Trim();
        if (!string.IsNullOrEmpty(cleaned) && !string.Equals(cleaned, title, StringComparison.OrdinalIgnoreCase))
            return await TryFetchNetEaseOnceAsync(songKey, cleaned, artist, durationMs, ct);
        return null;
    }

    private async Task<MiniLyricDoc?> TryFetchNetEaseOnceAsync(string songKey, string title, string artist, double durationMs, CancellationToken ct)
    {
        try
        {
            string query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
            var sUrl = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&offset=0&total=true&limit=6";
            using var sReq = new HttpRequestMessage(HttpMethod.Get, sUrl);
            sReq.Headers.Referrer = new Uri("https://music.163.com/");
            sReq.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");

            using var sResp = await _http.SendAsync(sReq, ct);
            if (!sResp.IsSuccessStatusCode) return null;
            string sJson = await sResp.Content.ReadAsStringAsync(ct);

            string? bestId = null;
            double bestDiff = double.MaxValue;
            using (var doc = JsonDocument.Parse(sJson))
            {
                if (!doc.RootElement.TryGetProperty("result", out var res)
                    || !res.TryGetProperty("songs", out var songs)
                    || songs.ValueKind != JsonValueKind.Array)
                    return null;

                foreach (var song in songs.EnumerateArray())
                {
                    string id = song.TryGetProperty("id", out var idEl) ? idEl.GetRawText().Trim('"') : "";
                    double dur = song.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? dv : 0;
                    if (string.IsNullOrEmpty(id)) continue;
                    double diff = durationMs > 1000 ? Math.Abs(dur - durationMs) : 0;
                    if (bestId == null || diff < bestDiff)
                    {
                        bestId = id;
                        bestDiff = diff;
                    }
                }
            }
            if (string.IsNullOrEmpty(bestId)) return null;

            var lUrl = $"https://music.163.com/api/song/lyric?id={Uri.EscapeDataString(bestId)}&lv=1&kv=1&tv=1";
            using var lReq = new HttpRequestMessage(HttpMethod.Get, lUrl);
            lReq.Headers.Referrer = new Uri("https://music.163.com/");
            lReq.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");
            using var lResp = await _http.SendAsync(lReq, ct);
            if (!lResp.IsSuccessStatusCode) return null;

            string lJson = await lResp.Content.ReadAsStringAsync(ct);
            using var lDoc = JsonDocument.Parse(lJson);
            string? lrc = GetNestedString(lDoc.RootElement, "lrc", "lyric");
            string? trans = GetNestedString(lDoc.RootElement, "tlyric", "lyric");
            if (string.IsNullOrWhiteSpace(lrc)) return null;

            var lines = ParseLrc(lrc, trans);
            if (lines.Count >= 2)
                return new MiniLyricDoc { SongKey = songKey, Source = "netease", Lines = lines };
        }
        catch { }
        return null;
    }

    public static List<LyricLine> ParseLrc(string mainLrc, string? transLrc)
    {
        var rawMain = ParseRawTimedLines(mainLrc);
        if (rawMain.Count == 0) return [];

        Dictionary<long, string>? transMap = null;
        if (!string.IsNullOrWhiteSpace(transLrc))
        {
            transMap = new Dictionary<long, string>();
            foreach (var (ms, txt) in ParseRawTimedLines(transLrc))
            {
                long bucket = (long)Math.Round(ms / 200.0);
                if (!transMap.ContainsKey(bucket) && !string.IsNullOrWhiteSpace(txt))
                    transMap[bucket] = txt;
            }
        }

        var result = new List<LyricLine>(rawMain.Count);
        for (int i = 0; i < rawMain.Count; i++)
        {
            var (startMs, text) = rawMain[i];
            if (string.IsNullOrWhiteSpace(text)) continue;
            double endMs = i + 1 < rawMain.Count ? Math.Max(startMs + 800, rawMain[i + 1].Ms) : startMs + 5000;
            string? tText = null;
            if (transMap != null)
            {
                long b = (long)Math.Round(startMs / 200.0);
                if (transMap.TryGetValue(b, out var tv) || transMap.TryGetValue(b - 1, out tv) || transMap.TryGetValue(b + 1, out tv))
                {
                    if (!string.Equals(tv, text, StringComparison.OrdinalIgnoreCase))
                        tText = tv;
                }
            }
            result.Add(new LyricLine(startMs, endMs, text, tText));
        }
        return result;
    }

    private static List<(double Ms, string Text)> ParseRawTimedLines(string lrc)
    {
        var list = new List<(double Ms, string Text)>();
        foreach (var rawLine in lrc.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var matches = LrcTagRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = LrcTagRegex.Replace(rawLine, string.Empty).Trim();
            text = MultiSpaceRegex.Replace(text, " ");
            if (string.IsNullOrWhiteSpace(text)) continue;
            // 过滤常见的作词/作曲元信息噪音（保留前奏后正文）
            if (text.StartsWith("作词") || text.StartsWith("作曲") || text.StartsWith("编曲") || text.StartsWith("制作人"))
                continue;

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int min)) continue;
                if (!int.TryParse(m.Groups[2].Value, out int sec)) continue;
                double ms = (min * 60 + sec) * 1000.0;
                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value;
                    if (double.TryParse(frac, out double fv))
                        ms += frac.Length == 1 ? fv * 100 : frac.Length == 2 ? fv * 10 : fv;
                }
                list.Add((ms, text));
            }
        }
        list.Sort((a, b) => a.Ms.CompareTo(b.Ms));
        return list;
    }

    public static List<LyricLine> ParseTtml(string xml)
    {
        var result = new List<LyricLine>();
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var p in doc.Descendants().Where(x => x.Name.LocalName == "p"))
            {
                string? begin = p.Attribute("begin")?.Value;
                string? end = p.Attribute("end")?.Value;
                if (string.IsNullOrEmpty(begin)) continue;

                double startMs = ParseTtmlTimeMs(begin);
                double endMs = !string.IsNullOrEmpty(end) ? ParseTtmlTimeMs(end) : startMs + 4000;
                string text = string.Concat(p.Nodes()
                    .Where(n => n is XText || (n is XElement xe && xe.Name.LocalName == "span" && xe.Attribute("{http://www.w3.org/ns/ttml#metadata}role")?.Value != "x-bg"))
                    .Select(n => n is XText xt ? xt.Value : ((XElement)n).Value)).Trim();
                text = MultiSpaceRegex.Replace(text, " ");
                if (!string.IsNullOrWhiteSpace(text))
                    result.Add(new LyricLine(startMs, Math.Max(startMs + 500, endMs), text));
            }
            result.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        }
        catch { }
        return result;
    }

    private static double ParseTtmlTimeMs(string s)
    {
        s = s.Trim();
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^2], out double msVal))
            return msVal;
        if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^1], out double sVal))
            return sVal * 1000.0;

        var parts = s.Split(':');
        if (parts.Length == 3 && double.TryParse(parts[0], out double h) && double.TryParse(parts[1], out double m) && double.TryParse(parts[2], out double sec))
            return (h * 3600 + m * 60 + sec) * 1000.0;
        if (parts.Length == 2 && double.TryParse(parts[0], out double m2) && double.TryParse(parts[1], out double s2))
            return (m2 * 60 + s2) * 1000.0;
        return double.TryParse(s, out double raw) ? raw * 1000.0 : 0;
    }

    private static string? GetNestedString(JsonElement root, string objName, string propName)
    {
        if (root.TryGetProperty(objName, out var obj)
            && obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out var val)
            && val.ValueKind == JsonValueKind.String)
            return val.GetString();
        return null;
    }

    private static string CleanMatchToken(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
