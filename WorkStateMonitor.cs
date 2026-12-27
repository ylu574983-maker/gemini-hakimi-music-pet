using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HakimiPet;

public enum WorkActivityKind
{
    Normal,
    Coding,
    Chilling,
    Away
}

public readonly record struct WorkStateSnapshot(
    WorkActivityKind Kind,
    string AppName,
    string WindowTitle,
    int IdleSeconds,
    int ContinuousCodingMinutes,
    string StatusSummary);

/// <summary>
/// 纯本地只读电脑工作状态监听器（零网络、零隐私上传）。
/// 仅检测当前前台窗口进程名/标题关键词以及键鼠闲置时长。
/// </summary>
public sealed class WorkStateMonitor
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    private DateTime? _codingSince;
    private int _awayThresholdSeconds = 180; // 闲置 3 分钟判定为离开打盹

    private static readonly string[] CodingProcesses =
    [
        "code", "devenv", "rider64", "pycharm64", "idea64", "webstorm64", "clion64", "goland64",
        "windowsterminal", "powershell", "pwsh", "cmd", "wt", "blender", "antigravity",
        "cursor", "windsurf", "sublime_text", "notepad++", "obsidian", "notion",
        "winword", "excel", "powerpnt", "wps", "figma", "unity", "unrealeditor",
        "sldworks", "ugraf", "autocad", "acad", "kicad", "ltspice"
    ];

    private static readonly string[] ChillingProcesses =
    [
        "potplayer", "potplayermini64", "vlc", "mpv", "cloudmusic", "qqmusic", "spotify",
        "steam", "epicgameslauncher", "yuanshen", "genshinimpact", "starrail", "zenlesszonezero",
        "leagueclient", "valorant", "cs2", "dota2", "minecraft", "javaw"
    ];

    private static readonly string[] CodingTitleKeywords =
    [
        "visual studio", "vscode", "github", "gitlab", "stack overflow", "stackoverflow",
        "localhost", "documentation", "docs", "colab", "jupyter", "figma", "blender", "antigravity"
    ];

    private static readonly string[] ChillingTitleKeywords =
    [
        "bilibili", "哔哩哔哩", "youtube", "抖音", "douyin", "斗鱼", "虎牙", "twitch",
        "netflix", "爱奇艺", "腾讯视频", "优酷", "weibo", "微博", "知乎", "贴吧", "小红书",
        "steam", "游戏"
    ];

    public WorkStateSnapshot Poll()
    {
        int idleSec = GetIdleSeconds();
        if (idleSec >= _awayThresholdSeconds)
        {
            _codingSince = null;
            return new WorkStateSnapshot(
                WorkActivityKind.Away,
                "",
                "",
                idleSec,
                0,
                $"😴 键鼠已闲置 {idleSec / 60} 分钟");
        }

        string procName = string.Empty;
        string title = string.Empty;
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != 0)
                {
                    using var p = Process.GetProcessById((int)pid);
                    procName = p.ProcessName.ToLowerInvariant();
                }

                var sb = new StringBuilder(256);
                if (GetWindowText(hwnd, sb, sb.Capacity) > 0)
                {
                    title = sb.ToString();
                }
            }
        }
        catch
        {
            // 个别高权限窗口或瞬间关闭窗口忽略即可
        }

        // 忽略桌宠自身窗口，避免切换状态时自干扰
        if (procName == "hakimipet")
        {
            int curMins = _codingSince.HasValue ? (int)(DateTime.UtcNow - _codingSince.Value).TotalMinutes : 0;
            return new WorkStateSnapshot(WorkActivityKind.Normal, procName, title, idleSec, curMins, "✨ 陪老板贴贴中");
        }

        string titleLower = title.ToLowerInvariant();
        WorkActivityKind kind = WorkActivityKind.Normal;

        if (ContainsAny(procName, CodingProcesses) || ContainsAny(titleLower, CodingTitleKeywords))
        {
            kind = WorkActivityKind.Coding;
        }
        else if (ContainsAny(procName, ChillingProcesses) || ContainsAny(titleLower, ChillingTitleKeywords))
        {
            kind = WorkActivityKind.Chilling;
        }

        int codingMins = 0;
        if (kind == WorkActivityKind.Coding)
        {
            _codingSince ??= DateTime.UtcNow;
            codingMins = (int)(DateTime.UtcNow - _codingSince.Value).TotalMinutes;
        }
        else
        {
            _codingSince = null;
        }

        string summary = kind switch
        {
            WorkActivityKind.Coding => codingMins >= 1 ? $"💻 陪老板搬砖中（已专注 {codingMins} 分钟）" : "💻 陪老板搬砖中",
            WorkActivityKind.Chilling => "😏 检测到摸鱼现场，惬意围观中",
            _ => "✨ 桌面巡逻待命中"
        };

        return new WorkStateSnapshot(kind, procName, title, idleSec, codingMins, summary);
    }

    private static bool ContainsAny(string text, string[] list)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string k in list)
        {
            if (text.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static int GetIdleSeconds()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return 0;
            uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
            return (int)(elapsedMs / 1000u);
        }
        catch
        {
            return 0;
        }
    }
}
