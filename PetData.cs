using System;
using System.IO;
using System.Text.Json;

namespace HakimiPet;

public enum PetMood
{
    Idle,
    Happy,
    Angry,
    Work,
    Chill,
    Sleep,
    Drag
}

public enum MovementMode
{
    AntiGravityFloat,
    TaskbarPatrol,
    Locked
}

public enum MusicVibePreference
{
    Auto,
    ChillHeadphones,
    HypeDj,
    Off
}

public enum LyricTranslationMode
{
    Translation,         // 优先中文译文，无译文时显示下一句预告（默认）
    Romanization,        // 优先罗马音/音译，无罗马音时回退译文或下一句
    TranslationAndRoman, // 同时显示罗马音与译文
    NextLineOnly,        // 关闭翻译，副行始终显示下一句预告
    OriginalOnly         // 纯净单行原文，隐藏副行
}

public class PetState
{
    public int Affinity { get; set; } = 15;
    public int PetSize { get; set; } = 220;
    public MovementMode MoveMode { get; set; } = MovementMode.AntiGravityFloat;
    public bool MuteBubbles { get; set; } = false;
    public bool Topmost { get; set; } = true;
    public bool DrinkReminderEnabled { get; set; } = true;
    public bool Use3DMode { get; set; } = true;
    public bool FollowMouse3D { get; set; } = true;
    public bool AutoSpin3D { get; set; } = false;
    public bool AutoFollowWorkState { get; set; } = true;
    public bool AutoShowMonitorOnReply { get; set; } = true;
    public bool MusicLinkEnabled { get; set; } = true;
    public MusicVibePreference MusicVibeMode { get; set; } = MusicVibePreference.Auto;
    public bool MusicLyricBubblesEnabled { get; set; } = true;
    public bool ShowMusicCapsule { get; set; } = true;
    public bool ShowDesktopLyrics { get; set; } = true;
    public bool DesktopLyricsClickThrough { get; set; } = false;
    public double DesktopLyricsFontSize { get; set; } = 28.0;
    public double? DesktopLyricsLeft { get; set; }
    public double? DesktopLyricsTop { get; set; }
    public int GlobalLyricOffsetMs { get; set; } = 0;
    public LyricTranslationMode LyricTranslationMode { get; set; } = LyricTranslationMode.Translation;
    public Dictionary<string, int> LyricOffsetsMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ManualExpression { get; set; } = "auto";
    // 旧字段保留以兼容反序列化既有 state.json
    public double QuotaBaselinePercent { get; set; } = 100.0;
    public double QuotaBaselineWeeklyCostUsd { get; set; } = -1.0;
    public double QuotaEstimatedWeeklyBudgetUsd { get; set; } = 14.0;
    public DateTime? QuotaCalibratedAtUtc { get; set; }
    // v3 Orchestrator 多模型分档校准（Weekly limit + 5h limit）
    public int QuotaSchemaVersion { get; set; } = 3;
    public double WeeklyQuotaBaselinePct { get; set; } = 100.0;
    public double WeeklyQuotaBaselineCostUsd { get; set; } = -1.0;
    public double WeeklyQuotaBudgetUsd { get; set; } = 198.0;
    public DateTime? WeeklyQuotaResetAtUtc { get; set; }
    public double FiveHourQuotaBaselinePct { get; set; } = 100.0;
    public double FiveHourQuotaBaselineCostUsd { get; set; } = -1.0;
    public double FiveHourQuotaBudgetUsd { get; set; } = 18.5;
    public DateTime? FiveHourQuotaResetAtUtc { get; set; }
    // 独立的 Claude 配额池校准基线（按底层模型代号自动切换显示与校准）
    public double ClaudeWeeklyQuotaBaselinePct { get; set; } = 100.0;
    public double ClaudeWeeklyQuotaBaselineCostUsd { get; set; } = -1.0;
    public double ClaudeWeeklyQuotaBudgetUsd { get; set; } = 60.0;
    public DateTime? ClaudeWeeklyQuotaResetAtUtc { get; set; }
    public double ClaudeFiveHourQuotaBaselinePct { get; set; } = 100.0;
    public double ClaudeFiveHourQuotaBaselineCostUsd { get; set; } = -1.0;
    public double ClaudeFiveHourQuotaBudgetUsd { get; set; } = 8.0;
    public DateTime? ClaudeFiveHourQuotaResetAtUtc { get; set; }
    public double? LastLeft { get; set; }
    public double? LastTop { get; set; }

    public static string StateFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HakimiMusicEdition", "state.json");

    private static string LegacyStateFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HakimiDesktopPet", "state.json");

    public static PetState Load()
    {
        try
        {
            string sourcePath = File.Exists(StateFilePath) ? StateFilePath : LegacyStateFilePath;
            if (File.Exists(sourcePath))
            {
                string json = File.ReadAllText(sourcePath);
                var loaded = JsonSerializer.Deserialize<PetState>(json);
                if (loaded != null)
                {
                    loaded.PetSize = loaded.PetSize switch
                    {
                        <= 180 => 160,
                        <= 250 => 220,
                        <= 310 => 280,
                        _ => 340
                    };
                    if (loaded.QuotaSchemaVersion < 3)
                    {
                        if (loaded.QuotaSchemaVersion < 2)
                        {
                            loaded.WeeklyQuotaBaselinePct = 100.0;
                            loaded.WeeklyQuotaResetAtUtc = null;
                            loaded.FiveHourQuotaBaselinePct = 100.0;
                            loaded.FiveHourQuotaResetAtUtc = null;
                        }
                        loaded.QuotaSchemaVersion = 3;
                        loaded.WeeklyQuotaBudgetUsd = 198.0;
                        loaded.FiveHourQuotaBudgetUsd = 18.5;
                        loaded.WeeklyQuotaBaselineCostUsd = -1.0;
                        loaded.FiveHourQuotaBaselineCostUsd = -1.0;
                        loaded.QuotaCalibratedAtUtc = DateTime.UtcNow;
                        loaded.Save();
                    }
                    loaded.LyricOffsetsMs = loaded.LyricOffsetsMs != null
                        ? new Dictionary<string, int>(loaded.LyricOffsetsMs, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("PetState.Load", ex);
        }
        return new PetState();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(StateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StateFilePath, json);
        }
        catch (Exception ex)
        {
            App.LogCrash("PetState.Save", ex);
        }
    }

    public string GetLevelTitle()
    {
        if (Affinity >= 200) return "Lv.5 宇宙星主哈基米";
        if (Affinity >= 120) return "Lv.4 灵魂契约猫娘";
        if (Affinity >= 70) return "Lv.3 首席摸鱼官";
        if (Affinity >= 30) return "Lv.2 反重力搭子";
        return "Lv.1 初见星尘";
    }

    public int GetNextLevelThreshold()
    {
        if (Affinity >= 200) return 300;
        if (Affinity >= 120) return 200;
        if (Affinity >= 70) return 120;
        if (Affinity >= 30) return 70;
        return 30;
    }
}

public static class PetDialogues
{
    private static readonly Random Rng = new();

    public static readonly string[] IdleLines =
    [
        "老板，代码跑通了吗？别盯着报错发呆啦~",
        "反重力场运转正常，今天也在偷偷省算力！",
        "检测到空气中有一丝摸鱼的气息，本喵批准休息 3 分钟。",
        "嘶…这桌面的壁纸挺配本喵毛色的嘛。",
        "周额度只剩一点点没关系，本喵陪你省着花！",
        "双击我可以切换「专注搬砖」模式哦~",
        "记得偶尔眨眨眼、耸耸肩，颈椎可比 Bug 重要多了。"
    ];

    public static readonly string[] HappyLines =
    [
        "呼噜噜…老板手法不错嘛，加鸡腿！",
        "诶嘿，看在你夸我的份上，下一个 Bug 肯定一遍过！",
        "星尘充电完毕！今天也要贴贴~",
        "哼哼，虽然嘴上不说，其实超喜欢老板摸头的。",
        "心情指数 +100%！需要本喵帮你想变量名吗？"
    ];

    public static readonly string[] AngryLines =
    [
        "哈——！！别戳啦老板！毛都被你戳炸了！",
        "再戳就把你的周额度全拿去买小鱼干了喵！！",
        "飞机耳警告！本喵可不是解压捏捏乐！",
        "嘶哈——！快拿小鱼干赔罪，不然我就压住键盘！"
    ];

    public static readonly string[] DragLines =
    [
        "哇啊啊失重过载了！快放我下来！",
        "救命！反重力引擎要熄火啦，尾巴在乱晃！",
        "拎后颈皮是不讲武德的行为喵！",
        "晕头转向了…老板这是要把我拖去哪儿呀？"
    ];

    public static readonly string[] WorkLines =
    [
        "进入高能 Coding 模式！老板冲，我帮你盯着逻辑！",
        "键盘敲冒烟了…这一版绝对零 Bug 交卷！",
        "Shh…全神贯注搬砖中，编译一定会一次过！",
        "遇到怪 Bug 别慌，先深呼吸再加两行日志看看~"
    ];

    public static readonly string[] SleepLines =
    [
        "Zzz…梦里全是不限额度的顶级算力和烤秋刀鱼…",
        "本喵只是在后台休眠省电，才不是偷懒呢…Zzz",
        "呼…大尾巴抱起来好暖和…晚安星海…",
        "内存回收中…勿扰模式开启…Zzz"
    ];

    public static readonly string[] FeedFishLines =
    [
        "哇！是香喷喷的小鱼干！嚼嚼嚼…幸福感拉满！",
        "老板大气！这根小鱼干我能回味一整晚！",
        "呼噜噜~ 最爱小鱼干了，亲密度 UP！"
    ];

    public static readonly string[] FeedQuotaBatteryLines =
    [
        "竟然把珍贵的 15% 周额度分给我充电？！老板你人太好了，本喵誓死守护你的桌面！",
        "滴——高纯度算力电池已接入！能量满满，全功率陪老板干活！",
        "呜哇，这可是稀缺资源诶！本喵一定会省着点用，绝不乱跑后台！"
    ];

    public static readonly string[] PomodoroStartLines =
    [
        "25 分钟番茄钟启动！本喵陪你一起专注冲刺，加油老板！"
    ];

    public static readonly string[] PomodoroDoneLines =
    [
        "叮叮叮！25 分钟专注达成！快站起来伸个懒腰、喝口水吧~"
    ];

    public static readonly string[] DrinkReminderLines =
    [
        "老板喝水时间到啦！别让大脑和嗓子一起 DRY 掉哦~",
        "滴！45 分钟已过，快吨吨吨补点水，保持战斗力！"
    ];

    public static readonly string[] WelcomeLines =
    [
        "咻——反重力哈基米降落桌面！老板，今天也要一起开心干活呀~"
    ];

    public static readonly string[] CodingEnterLines =
    [
        "检测到老板切进干活模式！本喵乖乖在旁边陪你盯屏~",
        "专注伴随模式启动！这波代码肯定一遍过！",
        "高能 Coding 伴随中，遇到报错本喵帮你瞪它~"
    ];

    public static readonly string[] CodingEncourageLines =
    [
        "老板已经连续专注好一会儿啦，进度条肯定在疯狂上涨！",
        "稳住！别急着改架构，先跑个最小测试验证一下~",
        "本喵在这儿陪着你敲键盘呢，累了就伸个懒腰！"
    ];

    public static readonly string[] ChillCaughtLines =
    [
        "抓包！检测到老板正在摸鱼，本喵申请加入围观队列~",
        "哇，这波休息得很理直气壮嘛，尾巴都帮你晃起来了！",
        "适度摸鱼有益大脑缓存回收，看完了记得回来搬砖哦~"
    ];

    public static readonly string[] AwaySleepLines =
    [
        "老板离座啦？那本喵先在角落打个小盹省省电…Zzz",
        "键鼠安静好久了，进入低功耗呼噜待机模式…Zzz"
    ];

    public static readonly string[] WelcomeBackLines =
    [
        "喵！老板回来啦！精神满满继续陪你战斗~",
        "伸个懒腰上线！刚才睡得好香，老板准备接着干啥？"
    ];

    public static readonly string[] MusicTrackSwitchChillLines =
    [
        "🎧 这首挺舒服的，戴上星空耳机陪你慢慢听~",
        "♪ 切歌啦！旋律软乎乎的，尾巴也跟着轻摇起来了~",
        "🎧 氛围感拉满，本喵进入惬意听歌模式！"
    ];

    public static readonly string[] MusicTrackSwitchHypeLines =
    [
        "🎛 哇这鼓点上头了！墨镜戴好，DJ 哈基米上线！",
        "🔥 燃曲来袭！打碟台升起，老板准备一起摇摆！",
        "♪ 检测到高能 BPM！切换赛博蹦迪模式~"
    ];

    public static readonly string[] MusicDjDropLines =
    [
        "🎛 Drop 来了！全员起飞，发光柱冲到顶！",
        "🔥 这段副歌绝了，本喵把黑胶都搓冒烟啦！",
        "😎 墨镜一戴，谁都不爱，跟着重低音点头~"
    ];

    public static readonly string[] MusicPauseLines =
    [
        "⏸ 暂停啦？那本喵先把打碟台收起来歇会儿~",
        "音乐停了，耳机先摘下来透透气~"
    ];

    public static string Pick(string[] lines) => lines[Rng.Next(lines.Length)];
}
