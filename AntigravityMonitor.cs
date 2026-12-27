using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HakimiPet;

public sealed record AntigravityUsageSnapshot(
    string ConversationId,
    string ShortId,
    string ActiveModel,
    long InputTokens,
    long CacheReadTokens,
    long OutputTokens,
    long TotalTokens,
    long ContextTokens,
    long ContextWindowTokens,
    double CacheHitRatePct,
    double SessionCostUsd,
    double SessionSavedUsd,
    double FiveHourCostUsd,
    double FiveHourRemainingPct,
    string FiveHourResetInText,
    double WeeklyCostUsd,
    double WeeklyRemainingPct,
    string WeeklyResetInText,
    int StepsCount,
    bool HasData,
    string Note,
    string FinalReplySignature = "",
    string ActivePoolKey = "gemini",
    string ActivePoolLabel = "Gemini",
    string RawModelCode = "");

/// <summary>
/// 纯本地只读 Antigravity 对话 Token / 512K 上下文 / 缓存命中率 / 折算价格 / 双轨配额（5h + 周）监控器。
/// 直接读取 %USERPROFILE%\.gemini\antigravity\brain\*\.system_generated\logs\transcript.jsonl。
/// 零抓包、零端口探测、零网络上传。
/// </summary>
public sealed class AntigravityMonitor
{
    private const double UsdToCnyRate = 7.25;
    public const long DefaultContextWindow = 512_000;

    private static readonly Regex DurationRegex = new(
        @"^\s*(?:(?<d>\d+(?:\.\d+)?)\s*[dD天])?\s*(?:(?<h>\d+(?:\.\d+)?)\s*[hH小时时])?\s*(?:(?<m>\d+(?:\.\d+)?)\s*[mM分钟分])?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex LiteMiniRegex = new(
        @"(^|[-_])(lite|mini)($|[-_])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed class FileCacheEntry
    {
        public DateTime LastWriteUtc;
        public long FileLength;
        public long InputTokens;
        public long CacheReadTokens;
        public long OutputTokens;
        public long LastContextTokens;
        public int StepsCount;
        public string LastModel = string.Empty;
        public HashSet<string> ModelsUsed = new(StringComparer.OrdinalIgnoreCase);
        public double CostUsd;
        public double SavedUsd;
        public bool IsMainConversation;
        public int LastFinalReplyStep;
        public DateTime LastFinalReplyUtc;
        public List<(DateTime Utc, double CostUsd, string PoolKey)> CostEvents = new();
    }

    private readonly Dictionary<string, FileCacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private static string BrainRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "antigravity", "brain");

    public static double ToCny(double usd) => usd * UsdToCnyRate;

    public AntigravityUsageSnapshot ReadLatest(PetState state)
    {
        try
        {
            if (!Directory.Exists(BrainRoot))
            {
                return Empty("未找到 Antigravity 对话日志目录");
            }

            DateTime nowUtc = DateTime.UtcNow;
            bool stateDirty = false;

            // 1. 确保 Gemini / Claude 各自双周期到期自动滚期重置
            stateDirty |= EnsurePoolResetDates(state, "gemini", nowUtc);
            stateDirty |= EnsurePoolResetDates(state, "claude", nowUtc);

            DateTime g5Start = state.FiveHourQuotaResetAtUtc!.Value.AddHours(-5);
            DateTime gWStart = state.WeeklyQuotaResetAtUtc!.Value.AddDays(-7);
            DateTime c5Start = state.ClaudeFiveHourQuotaResetAtUtc!.Value.AddHours(-5);
            DateTime cWStart = state.ClaudeWeeklyQuotaResetAtUtc!.Value.AddDays(-7);
            DateTime earliestScan = gWStart < cWStart ? gWStart : cWStart;

            string? latestAnyPath = null;
            DateTime latestAnyTime = DateTime.MinValue;
            string? latestMainPath = null;
            DateTime latestMainTime = DateTime.MinValue;

            double g5Cost = 0.0, gWCost = 0.0;
            double c5Cost = 0.0, cWCost = 0.0;

            // 2. 扫描本地日志，按底层模型代号分别归集 Gemini 池与 Claude 池，并锁定活跃主对话
            foreach (string convDir in Directory.EnumerateDirectories(BrainRoot))
            {
                string logPath = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(logPath)) continue;

                FileInfo fi;
                try { fi = new FileInfo(logPath); }
                catch { continue; }

                bool needParse = fi.LastWriteTimeUtc >= earliestScan.AddDays(-1) || fi.LastWriteTimeUtc > latestMainTime || fi.LastWriteTimeUtc > latestAnyTime;
                FileCacheEntry? entry = needParse ? ParseCached(logPath, fi) : null;

                if (fi.LastWriteTimeUtc > latestAnyTime)
                {
                    latestAnyTime = fi.LastWriteTimeUtc;
                    latestAnyPath = logPath;
                }

                if (entry is { IsMainConversation: true } && fi.LastWriteTimeUtc > latestMainTime)
                {
                    latestMainTime = fi.LastWriteTimeUtc;
                    latestMainPath = logPath;
                }

                if (entry != null && fi.LastWriteTimeUtc >= earliestScan.AddDays(-1))
                {
                    foreach (var evt in entry.CostEvents)
                    {
                        if (evt.PoolKey == "claude")
                        {
                            if (evt.Utc >= cWStart) cWCost += evt.CostUsd;
                            if (evt.Utc >= c5Start) c5Cost += evt.CostUsd;
                        }
                        else
                        {
                            if (evt.Utc >= gWStart) gWCost += evt.CostUsd;
                            if (evt.Utc >= g5Start) g5Cost += evt.CostUsd;
                        }
                    }
                }
            }

            string? latestPath = latestMainPath ?? latestAnyPath;
            if (string.IsNullOrEmpty(latestPath))
            {
                if (stateDirty) state.Save();
                return Empty("暂无活跃对话日志");
            }

            var latestInfo = new FileInfo(latestPath);
            var cur = ParseCached(latestPath, latestInfo);

            // 3. 首次定基（各自池以当前窗口累计消费为锚点）
            if (state.FiveHourQuotaBaselineCostUsd < 0)
            {
                state.FiveHourQuotaBaselineCostUsd = g5Cost;
                state.QuotaCalibratedAtUtc = nowUtc;
                stateDirty = true;
            }
            if (state.WeeklyQuotaBaselineCostUsd < 0)
            {
                state.WeeklyQuotaBaselineCostUsd = gWCost;
                state.QuotaCalibratedAtUtc = nowUtc;
                stateDirty = true;
            }
            if (state.ClaudeFiveHourQuotaBaselineCostUsd < 0)
            {
                state.ClaudeFiveHourQuotaBaselineCostUsd = c5Cost;
                stateDirty = true;
            }
            if (state.ClaudeWeeklyQuotaBaselineCostUsd < 0)
            {
                state.ClaudeWeeklyQuotaBaselineCostUsd = cWCost;
                stateDirty = true;
            }
            if (stateDirty)
            {
                state.Save();
            }

            // 4. 根据当前活跃对话底层模型代号，自动切换显示的配额池、预算与上下文上限！
            string activePool = GetQuotaPool(cur.LastModel);
            bool isClaude = activePool == "claude";
            string activeLabel = isClaude ? "Claude" : "Gemini";

            double fiveCostUsd = isClaude ? c5Cost : g5Cost;
            double weekCostUsd = isClaude ? cWCost : gWCost;
            double fiveBasePct = isClaude ? state.ClaudeFiveHourQuotaBaselinePct : state.FiveHourQuotaBaselinePct;
            double fiveBaseCost = isClaude ? state.ClaudeFiveHourQuotaBaselineCostUsd : state.FiveHourQuotaBaselineCostUsd;
            double fiveBudget = Math.Max(isClaude ? 1.5 : 4.0, isClaude ? state.ClaudeFiveHourQuotaBudgetUsd : state.FiveHourQuotaBudgetUsd);
            DateTime? fiveResetAt = isClaude ? state.ClaudeFiveHourQuotaResetAtUtc : state.FiveHourQuotaResetAtUtc;

            double weekBasePct = isClaude ? state.ClaudeWeeklyQuotaBaselinePct : state.WeeklyQuotaBaselinePct;
            double weekBaseCost = isClaude ? state.ClaudeWeeklyQuotaBaselineCostUsd : state.WeeklyQuotaBaselineCostUsd;
            double weekBudget = Math.Max(isClaude ? 10.0 : 30.0, isClaude ? state.ClaudeWeeklyQuotaBudgetUsd : state.WeeklyQuotaBudgetUsd);
            DateTime? weekResetAt = isClaude ? state.ClaudeWeeklyQuotaResetAtUtc : state.WeeklyQuotaResetAtUtc;

            double fiveRemainingPct = Math.Clamp(fiveBasePct - (Math.Max(0.0, fiveCostUsd - fiveBaseCost) / fiveBudget * 100.0), 0.0, 100.0);
            double weekRemainingPct = Math.Clamp(weekBasePct - (Math.Max(0.0, weekCostUsd - weekBaseCost) / weekBudget * 100.0), 0.0, 100.0);

            string convId = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(latestPath)))!) ?? "";
            string shortId = convId.Length >= 8 ? convId[..8] : convId;
            long totalTok = cur.InputTokens + cur.CacheReadTokens + cur.OutputTokens;
            long promptTotal = cur.InputTokens + cur.CacheReadTokens;
            double hitPct = promptTotal > 0 ? (double)cur.CacheReadTokens / promptTotal * 100.0 : 0.0;

            string replySig = cur.LastFinalReplyStep > 0
                ? $"{convId}:{cur.LastFinalReplyStep}:{cur.LastFinalReplyUtc.Ticks}"
                : "";

            string modelDisplay = isClaude
                ? FormatModelName(cur.LastModel)
                : FormatSessionModelSummary(cur.ModelsUsed, cur.LastModel);

            return new AntigravityUsageSnapshot(
                ConversationId: convId,
                ShortId: shortId,
                ActiveModel: modelDisplay,
                InputTokens: cur.InputTokens,
                CacheReadTokens: cur.CacheReadTokens,
                OutputTokens: cur.OutputTokens,
                TotalTokens: totalTok,
                ContextTokens: cur.LastContextTokens,
                ContextWindowTokens: GetContextWindowForModel(cur.LastModel),
                CacheHitRatePct: hitPct,
                SessionCostUsd: cur.CostUsd,
                SessionSavedUsd: cur.SavedUsd,
                FiveHourCostUsd: fiveCostUsd,
                FiveHourRemainingPct: fiveRemainingPct,
                FiveHourResetInText: FormatResetIn(fiveResetAt, nowUtc),
                WeeklyCostUsd: weekCostUsd,
                WeeklyRemainingPct: weekRemainingPct,
                WeeklyResetInText: FormatResetIn(weekResetAt, nowUtc),
                StepsCount: cur.StepsCount,
                HasData: true,
                Note: $"{activeLabel} 池多模型加权估算（自动随底层模型切换）",
                FinalReplySignature: replySig,
                ActivePoolKey: activePool,
                ActivePoolLabel: activeLabel,
                RawModelCode: cur.LastModel);
        }
        catch (Exception ex)
        {
            App.LogCrash("AntigravityMonitor.ReadLatest", ex);
            return Empty("读取本地监控日志出错");
        }
    }

    private static bool EnsurePoolResetDates(PetState state, string poolKey, DateTime nowUtc)
    {
        bool dirty = false;
        if (poolKey == "claude")
        {
            if (!state.ClaudeFiveHourQuotaResetAtUtc.HasValue)
            {
                state.ClaudeFiveHourQuotaResetAtUtc = nowUtc.AddHours(5);
                dirty = true;
            }
            while (nowUtc >= state.ClaudeFiveHourQuotaResetAtUtc.Value)
            {
                state.ClaudeFiveHourQuotaResetAtUtc = state.ClaudeFiveHourQuotaResetAtUtc.Value.AddHours(5);
                state.ClaudeFiveHourQuotaBaselinePct = 100.0;
                state.ClaudeFiveHourQuotaBaselineCostUsd = 0.0;
                dirty = true;
            }
            if (!state.ClaudeWeeklyQuotaResetAtUtc.HasValue)
            {
                state.ClaudeWeeklyQuotaResetAtUtc = nowUtc.AddDays(7);
                dirty = true;
            }
            while (nowUtc >= state.ClaudeWeeklyQuotaResetAtUtc.Value)
            {
                state.ClaudeWeeklyQuotaResetAtUtc = state.ClaudeWeeklyQuotaResetAtUtc.Value.AddDays(7);
                state.ClaudeWeeklyQuotaBaselinePct = 100.0;
                state.ClaudeWeeklyQuotaBaselineCostUsd = 0.0;
                dirty = true;
            }
            return dirty;
        }

        if (!state.FiveHourQuotaResetAtUtc.HasValue)
        {
            state.FiveHourQuotaResetAtUtc = nowUtc.AddHours(5);
            dirty = true;
        }
        while (nowUtc >= state.FiveHourQuotaResetAtUtc.Value)
        {
            state.FiveHourQuotaResetAtUtc = state.FiveHourQuotaResetAtUtc.Value.AddHours(5);
            state.FiveHourQuotaBaselinePct = 100.0;
            state.FiveHourQuotaBaselineCostUsd = 0.0;
            dirty = true;
        }
        if (!state.WeeklyQuotaResetAtUtc.HasValue)
        {
            state.WeeklyQuotaResetAtUtc = nowUtc.AddDays(7);
            dirty = true;
        }
        while (nowUtc >= state.WeeklyQuotaResetAtUtc.Value)
        {
            state.WeeklyQuotaResetAtUtc = state.WeeklyQuotaResetAtUtc.Value.AddDays(7);
            state.WeeklyQuotaBaselinePct = 100.0;
            state.WeeklyQuotaBaselineCostUsd = 0.0;
            dirty = true;
        }
        return dirty;
    }

    public void CalibrateQuotas(
        PetState state,
        double? fiveHourPct,
        TimeSpan? fiveHourResetIn,
        double? weeklyPct,
        TimeSpan? weeklyResetIn,
        double curFiveHourCost,
        double curWeeklyCost,
        string poolKey = "gemini")
    {
        DateTime nowUtc = DateTime.UtcNow;
        bool isClaude = string.Equals(poolKey, "claude", StringComparison.OrdinalIgnoreCase);

        if (isClaude)
        {
            if (fiveHourPct.HasValue)
            {
                double clamped = Math.Clamp(fiveHourPct.Value, 0.0, 100.0);
                double oldPct = state.ClaudeFiveHourQuotaBaselinePct;
                double oldCost = state.ClaudeFiveHourQuotaBaselineCostUsd;
                if (!fiveHourResetIn.HasValue && oldCost >= 0 && curFiveHourCost - oldCost >= 0.25 && oldPct - clamped >= 2.0)
                {
                    double inferred = (curFiveHourCost - oldCost) / ((oldPct - clamped) / 100.0);
                    if (inferred is >= 1.5 and <= 80.0)
                    {
                        state.ClaudeFiveHourQuotaBudgetUsd = state.ClaudeFiveHourQuotaBudgetUsd * 0.4 + inferred * 0.6;
                    }
                }
                state.ClaudeFiveHourQuotaBaselinePct = clamped;
                state.ClaudeFiveHourQuotaBaselineCostUsd = Math.Max(0.0, curFiveHourCost);
            }
            if (fiveHourResetIn.HasValue && fiveHourResetIn.Value > TimeSpan.Zero)
            {
                state.ClaudeFiveHourQuotaResetAtUtc = nowUtc.Add(fiveHourResetIn.Value);
            }
            if (weeklyPct.HasValue)
            {
                double clamped = Math.Clamp(weeklyPct.Value, 0.0, 100.0);
                double oldPct = state.ClaudeWeeklyQuotaBaselinePct;
                double oldCost = state.ClaudeWeeklyQuotaBaselineCostUsd;
                if (!weeklyResetIn.HasValue && oldCost >= 0 && curWeeklyCost - oldCost >= 0.8 && oldPct - clamped >= 2.0)
                {
                    double inferred = (curWeeklyCost - oldCost) / ((oldPct - clamped) / 100.0);
                    if (inferred is >= 10.0 and <= 500.0)
                    {
                        state.ClaudeWeeklyQuotaBudgetUsd = state.ClaudeWeeklyQuotaBudgetUsd * 0.4 + inferred * 0.6;
                    }
                }
                state.ClaudeWeeklyQuotaBaselinePct = clamped;
                state.ClaudeWeeklyQuotaBaselineCostUsd = Math.Max(0.0, curWeeklyCost);
            }
            if (weeklyResetIn.HasValue && weeklyResetIn.Value > TimeSpan.Zero)
            {
                state.ClaudeWeeklyQuotaResetAtUtc = nowUtc.Add(weeklyResetIn.Value);
            }
            state.QuotaCalibratedAtUtc = nowUtc;
            state.Save();
            return;
        }

        if (fiveHourPct.HasValue)
        {
            double clamped = Math.Clamp(fiveHourPct.Value, 0.0, 100.0);
            double oldPct = state.FiveHourQuotaBaselinePct;
            double oldCost = state.FiveHourQuotaBaselineCostUsd;
            // 同一周期内若消耗差和百分比差均显著，平滑自学习 5h 预算基数
            if (!fiveHourResetIn.HasValue && oldCost >= 0 && curFiveHourCost - oldCost >= 0.4 && oldPct - clamped >= 2.0)
            {
                double inferred = (curFiveHourCost - oldCost) / ((oldPct - clamped) / 100.0);
                if (inferred is >= 4.0 and <= 120.0)
                {
                    state.FiveHourQuotaBudgetUsd = state.FiveHourQuotaBudgetUsd * 0.4 + inferred * 0.6;
                }
            }
            state.FiveHourQuotaBaselinePct = clamped;
            state.FiveHourQuotaBaselineCostUsd = Math.Max(0.0, curFiveHourCost);
        }

        if (fiveHourResetIn.HasValue && fiveHourResetIn.Value > TimeSpan.Zero)
        {
            state.FiveHourQuotaResetAtUtc = nowUtc.Add(fiveHourResetIn.Value);
        }

        if (weeklyPct.HasValue)
        {
            double clamped = Math.Clamp(weeklyPct.Value, 0.0, 100.0);
            double oldPct = state.WeeklyQuotaBaselinePct;
            double oldCost = state.WeeklyQuotaBaselineCostUsd;
            if (!weeklyResetIn.HasValue && oldCost >= 0 && curWeeklyCost - oldCost >= 1.5 && oldPct - clamped >= 2.0)
            {
                double inferred = (curWeeklyCost - oldCost) / ((oldPct - clamped) / 100.0);
                if (inferred is >= 30.0 and <= 1000.0)
                {
                    state.WeeklyQuotaBudgetUsd = state.WeeklyQuotaBudgetUsd * 0.4 + inferred * 0.6;
                }
            }
            state.WeeklyQuotaBaselinePct = clamped;
            state.WeeklyQuotaBaselineCostUsd = Math.Max(0.0, curWeeklyCost);
            state.QuotaBaselinePercent = clamped;
            state.QuotaBaselineWeeklyCostUsd = Math.Max(0.0, curWeeklyCost);
        }

        if (weeklyResetIn.HasValue && weeklyResetIn.Value > TimeSpan.Zero)
        {
            state.WeeklyQuotaResetAtUtc = nowUtc.Add(weeklyResetIn.Value);
        }

        state.QuotaCalibratedAtUtc = nowUtc;
        state.Save();
    }

    public static string FormatResetIn(DateTime? resetAtUtc, DateTime? nowUtcOverride = null)
    {
        if (!resetAtUtc.HasValue) return "-";
        DateTime now = nowUtcOverride ?? DateTime.UtcNow;
        TimeSpan left = resetAtUtc.Value - now;
        if (left <= TimeSpan.Zero) return "即将重置";
        if (left.TotalDays >= 1.0)
        {
            int d = (int)Math.Floor(left.TotalDays);
            int h = left.Hours;
            return h > 0 ? $"{d}d {h}h" : $"{d}d";
        }
        int hrs = (int)Math.Floor(left.TotalHours);
        int mins = left.Minutes;
        if (hrs > 0) return $"{hrs}h {mins}m";
        return $"{Math.Max(1, mins)}m";
    }

    public static bool TryParseResetDuration(string text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = DurationRegex.Match(text);
        if (!m.Success) return false;
        bool any = false;
        double totalMinutes = 0.0;
        if (m.Groups["d"].Success && double.TryParse(m.Groups["d"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            totalMinutes += d * 1440.0;
            any = true;
        }
        if (m.Groups["h"].Success && double.TryParse(m.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
        {
            totalMinutes += h * 60.0;
            any = true;
        }
        if (m.Groups["m"].Success && double.TryParse(m.Groups["m"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double min))
        {
            totalMinutes += min;
            any = true;
        }
        if (!any || totalMinutes <= 0) return false;
        duration = TimeSpan.FromMinutes(totalMinutes);
        return true;
    }

    private FileCacheEntry ParseCached(string path, FileInfo fi)
    {
        if (_cache.TryGetValue(path, out var hit)
            && hit.LastWriteUtc == fi.LastWriteTimeUtc
            && hit.FileLength == fi.Length)
        {
            return hit;
        }

        var entry = new FileCacheEntry
        {
            LastWriteUtc = fi.LastWriteTimeUtc,
            FileLength = fi.Length
        };

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                bool maybeUser = !entry.IsMainConversation && line.Contains("\"USER_INPUT\"", StringComparison.Ordinal);
                bool maybePlan = line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal);
                if (!maybeUser && !maybePlan) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var tProp)) continue;
                    string? rowType = tProp.GetString();

                    if (rowType == "USER_INPUT")
                    {
                        if (root.TryGetProperty("source", out var sProp) && sProp.GetString() == "USER_EXPLICIT")
                        {
                            entry.IsMainConversation = true;
                        }
                        continue;
                    }
                    if (rowType != "PLANNER_RESPONSE") continue;

                    long inTok = GetLong(root, "input_tokens");
                    long cacheTok = GetLong(root, "cache_read_tokens");
                    long outTok = GetLong(root, "output_tokens");
                    string model = root.TryGetProperty("model", out var mProp) ? (mProp.GetString() ?? "") : "";

                    DateTime evtUtc = fi.LastWriteTimeUtc;
                    if (root.TryGetProperty("created_at", out var tsProp)
                        && tsProp.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(
                            tsProp.GetString(),
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                            out var parsedTs))
                    {
                        evtUtc = parsedTs;
                    }

                    entry.InputTokens += inTok;
                    entry.CacheReadTokens += cacheTok;
                    entry.OutputTokens += outTok;
                    entry.StepsCount++;
                    if (inTok > 0 || cacheTok > 0)
                    {
                        entry.LastContextTokens = inTok + cacheTok;
                    }
                    if (!string.IsNullOrEmpty(model))
                    {
                        entry.LastModel = model;
                        entry.ModelsUsed.Add(model);
                    }

                    // 判断是否为向用户输出的最终回复（status=DONE、无 tool_calls、content 非空）
                    bool statusDone = !root.TryGetProperty("status", out var stProp)
                        || stProp.ValueKind != JsonValueKind.String
                        || stProp.GetString() == "DONE";
                    bool hasToolCalls = root.TryGetProperty("tool_calls", out var tcProp)
                        && tcProp.ValueKind == JsonValueKind.Array
                        && tcProp.GetArrayLength() > 0;
                    bool hasContent = root.TryGetProperty("content", out var cProp)
                        && cProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(cProp.GetString());
                    if (statusDone && !hasToolCalls && hasContent)
                    {
                        int stepIdx = (int)GetLong(root, "step_index");
                        entry.LastFinalReplyStep = stepIdx > 0 ? stepIdx : entry.StepsCount;
                        entry.LastFinalReplyUtc = evtUtc;
                    }

                    var (inRate, cacheRate, outRate) = GetModelPricingPerM(model);
                    double actualUsd = (inTok * inRate + cacheTok * cacheRate + outTok * outRate) / 1_000_000.0;
                    double noCacheUsd = ((inTok + cacheTok) * inRate + outTok * outRate) / 1_000_000.0;
                    entry.CostUsd += actualUsd;
                    entry.SavedUsd += Math.Max(0.0, noCacheUsd - actualUsd);
                    entry.CostEvents.Add((evtUtc, actualUsd, GetQuotaPool(model)));
                }
                catch
                {
                    // 忽略正在写入中的末尾半行 JSON
                }
            }
        }
        catch
        {
            // 文件被瞬时占用时保留旧值或空值
        }

        _cache[path] = entry;
        return entry;
    }

    private static long GetLong(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var p)) return 0;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)) return Math.Max(0, v);
        return 0;
    }

    /// <summary>按底层模型代号路由所属独立配额池（claude / gemini）。</summary>
    public static string GetQuotaPool(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "gemini";
        string m = model.ToLowerInvariant();
        if (m.Contains("claude") || m.Contains("sonnet") || m.Contains("opus") || m.Contains("haiku"))
            return "claude";
        return "gemini";
    }

    public static long GetContextWindowForModel(string model) =>
        GetQuotaPool(model) == "claude" ? 840_000 : DefaultContextWindow;

    public static bool IsGeminiQuotaModel(string model) => GetQuotaPool(model) == "gemini";

    /// <summary>按词边界与模型档位返回公开 API 单价估算（$/1M tokens: input, cache_read, output）。
    /// 注意：必须用词边界正则匹配 mini，避免误伤 "gemini" 里的 "mini" 子串！</summary>
    private static (double inRate, double cacheRate, double outRate) GetModelPricingPerM(string model)
    {
        string m = (model ?? string.Empty).ToLowerInvariant();
        if (LiteMiniRegex.IsMatch(m))
            return (0.10, 0.01, 0.40);
        if (m.Contains("hydrogen") || m.Contains("flash"))
            return (0.30, 0.03, 2.50);
        if (m.Contains("helium") || m.Contains("carbon"))
            return (0.50, 0.05, 3.00);
        if (m.Contains("claude"))
            return m.Contains("opus") ? (5.00, 0.50, 25.00) : (3.00, 0.30, 15.00);
        // neon / pro / orchestrator 等旗舰规划主力档
        return (2.00, 0.20, 12.00);
    }

    public static string FormatSessionModelSummary(HashSet<string> modelsUsed, string lastModel)
    {
        bool hasNeon = false, hasCarbon = false, hasHelium = false, hasHydrogen = false, hasOrch = false;
        foreach (var raw in modelsUsed)
        {
            string m = raw.ToLowerInvariant();
            if (m.Contains("orchestrator")) hasOrch = true;
            if (m.Contains("neon")) hasNeon = true;
            if (m.Contains("carbon")) hasCarbon = true;
            if (m.Contains("helium")) hasHelium = true;
            if (m.Contains("hydrogen")) hasHydrogen = true;
        }
        if (hasOrch || (hasNeon && hasHelium))
        {
            string planner = hasCarbon ? "Carbon" : "Neon";
            string exec = hasHelium ? "Helium" : (hasHydrogen ? "Hydrogen" : "Flash");
            return $"Orchestrator ({planner}+{exec})";
        }
        if (hasCarbon && (hasHelium || hasHydrogen))
        {
            string exec = hasHelium ? "Helium" : "Hydrogen";
            return $"Orchestrator (Carbon+{exec})";
        }
        return FormatModelName(lastModel);
    }

    public static string FormatModelName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Gemini";
        return raw.Replace("gemini-", "Gemini ")
                  .Replace("-", " ")
                  .Trim();
    }

    public static string FormatTokens(long n)
    {
        if (n >= 1_000_000) return $"{n / 1_000_000.0:0.00}M";
        if (n >= 1_000) return $"{n / 1_000.0:0.0}K";
        return n.ToString();
    }

    public static string FormatWindowTokens(long n)
    {
        if (n >= 1_000_000 && n % 1_000_000 == 0) return $"{n / 1_000_000}M";
        if (n >= 1_000 && n % 1_000 == 0) return $"{n / 1_000}K";
        return FormatTokens(n);
    }

    private static AntigravityUsageSnapshot Empty(string note) =>
        new("", "-", "-", 0, 0, 0, 0, 0, DefaultContextWindow, 0, 0, 0, 0, 0, "-", 0, 0, "-", 0, false, note);
}
