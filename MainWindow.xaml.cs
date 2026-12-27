using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Path = System.IO.Path;
using Shapes = System.Windows.Shapes;
using WinForms = System.Windows.Forms;
using WpfApp = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;

namespace HakimiPet;

public partial class MainWindow : Window
{
    private readonly PetState _state;
    private readonly Dictionary<string, BitmapImage> _frames = new(StringComparer.OrdinalIgnoreCase);
    private string _currentFrameKey = string.Empty;
    private readonly Random _rng = new();

    private PetMood _mood = PetMood.Idle;
    private PetMood _moodBeforeDrag = PetMood.Idle;
    private DateTime _moodRevertAt = DateTime.MaxValue;

    // 逐帧动画、自然眨眼与 2D 坐桌氛围动效
    private double _animAccum;
    private int _animStep;
    private double _nextBlinkIn = 3.2;
    private double _blinkTimeLeft;
    private bool _pendingDoubleBlink;
    private double _nextDeskSmileIn = 5.2;
    private double _deskSmileLeft;
    private double _coffeeSteamCooldown = 0.35;
    private double _codeGlyphCooldown = 0.9;

    // 帧动画与物理
    private TimeSpan _lastFrameTime = TimeSpan.Zero;
    private double _elapsed;
    private double _facing = 1.0; // 1 = 朝右/默认, -1 = 翻转
    private double _squashVelocity;
    private double _squashOffset;
    private double _currentAngle;
    private double _targetAngle;
    // 被提溜后脖颈时的阻尼单摆物理（正值表示下半身向右甩，2D/3D 方向严格一致）
    private double _dragSwingRightDeg;
    private double _dragSwingVel;
    private double _dragStretch;

    // 重力与巡逻速度（DIP/秒）
    private double _vx;
    private double _vy;
    private bool _isFalling;
    private double _patrolTargetX;
    private double _floatTargetX;
    private double _floatTargetY;
    private bool _hasMoveTarget;

    // 拖拽、旋转与点击识别
    private bool _isPointerDown;
    private bool _isDragging;
    private bool _isOrbiting;
    private UIElement? _capturedSurface;
    private WpfPoint _dragStartScreen;
    private WpfPoint _lastScreenPos;
    private double _windowStartLeft;
    private double _windowStartTop;
    private DateTime _lastDragMoveTime;
    private DateTime _lastLeftClickUp = DateTime.MinValue;
    private readonly Queue<DateTime> _recentPokeTimes = new();

    // 3D 模型、骨骼蒙皮播放器与姿态控制
    private bool _has3DModel;
    private bool _is3DActive;
    private HakimiRigPlayer? _rigPlayer;
    private double _userYawDeg;
    private double _userPitchDeg;
    private double _curRotX;
    private double _curRotY;
    private double _curRotZ;
    private double _spinBurstDeg;
    private double _jumpOffset;
    private double _jumpVel;
    private double _orbitStartYaw;
    private double _orbitStartPitch;

    // 3D 迷你办公桌与 5 幕工作演出状态机
    private enum WorkDeskStage
    {
        None,
        WalkingToDesk,
        SittingDown,
        WorkingAtDesk,
        StandingUp,
        WalkingOut
    }

    private WorkDesk3D? _workDesk;
    private MusicProps3D? _musicProps;
    private readonly AudioBeatAnalyzer _beatAnalyzer = new();
    private readonly MusicSessionMonitor _musicMonitor = new();
    private readonly MiniLyricsService _lyricsService = new();
    private readonly LyricAutoCalibrator _lyricCalibrator = new();
    private string _calibratorStatusText = string.Empty;
    private LyricsOverlayWindow? _lyricsOverlay;
    private double _demoLyricClock;
    private static readonly (string Main, string Sub)[] DemoDjLyrics =
    [
        ("Drop 来了！跟着 128 BPM 重低音一起起飞", "♪ 哈基米 35 骨真·搓盘模式 · 全员摇摆"),
        ("左手扣住星空耳罩，右手按稳黑胶转盘", "♪ Scratch & Mix · 7 段发光 EQ 拉满"),
        ("霓虹星尘炸满屏幕，今晚绝不中途犯困", "♪ 鼠标悬停歌词可拖拽 / 调字号 / 穿透锁定"),
        ("把烦恼丢进低音炮，跟反重力一起失重", "♪ 反重力哈基米 · 音乐律动版 Live")
    ];
    private static readonly (string Main, string Sub)[] DemoChillLyrics =
    [
        ("戴上发光星空耳机，慢慢听完这首晚风", "♪ Lo-Fi 78 BPM · 温柔摇摆模式"),
        ("把屏幕调暗一点，让旋律飘在桌角陪伴", "♪ 支持 Apple Music / 网易云 / Spotify 实时歌词"),
        ("每一句歌词都会随进度轻轻扫过星光", "♪ 悬停可调整字号、位置或锁定点击穿透"),
        ("不急着赶路啦，喝口温水歇一会吧~", "♪ 反重力哈基米 · 治愈听歌中")
    ];
    private CancellationTokenSource? _lyricsCts;
    private MusicPlaybackSnapshot _lastMusicSnap = new();
    private MiniLyricDoc? _currentLyrics;
    private string _currentCoverHash = string.Empty;
    private string _lastTrackAnnouncedKey = string.Empty;
    private DateTime _lastTrackAnnounceAt = DateTime.MinValue;
    private DateTime _lastLyricHumAt = DateTime.UtcNow;
    private DateTime _lastMusicHudUpdateAt = DateTime.MinValue;
    private DateTime _lastBeatNoteAt = DateTime.MinValue;
    private bool _musicDemoEnabled;
    private bool _musicDemoHype;
    private bool _isMusicHypeVisual;
    private bool _isDjDeckActive;
    private double _djDeckProgress;
    private double _coverSpinDeg;
    private double _beatBounceOffset;
    private AudioMetricsSnapshot _lastAudioMetrics;
    private bool _wasMusicPlaying;
    private bool _musicClosing;

    private WorkDeskStage _deskStage = WorkDeskStage.None;
    private double _deskProgress;          // 0=完全隐藏全身形态, 1=稳坐工位只露上半身
    private double _deskTargetLeft;
    private double _deskTargetTop;
    private double _walkOutLeft;
    private double _walkOutTop;
    private double _preWorkLeft;
    private double _preWorkTop;
    private bool _hasPreWorkPos;
    private int _codingConsecutivePolls;
    private int _nonCodingConsecutivePolls;
    private PetMood _postWorkMood = PetMood.Idle;
    private string? _postWorkLine;

    // 电脑工作状态跟进
    private readonly WorkStateMonitor _workMonitor = new();
    private readonly DispatcherTimer _workPollTimer = new();
    private WorkStateSnapshot _lastWorkSnap = new(WorkActivityKind.Normal, "", "", 0, 0, "✨ 桌面巡逻待命中");
    private WorkActivityKind _prevActivityKind = WorkActivityKind.Normal;
    private DateTime _lastEncourageAt = DateTime.UtcNow;
    private DateTime _lastDrinkSuggestAt = DateTime.UtcNow;
    private DateTime _lastChillCommentAt = DateTime.MinValue;
    private DateTime _manualMoodLockUntil = DateTime.MinValue;

    // 粒子系统
    private sealed class Particle
    {
        public UIElement Element = null!;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Life;
        public double MaxLife;
        public double Gravity;
        public double Spin;
        public double Angle;
        public double BaseScale;
        public double DriftPhase;
        public double DriftAmp;
        public bool GrowOnFade;
    }

    private readonly List<Particle> _particles = new();
    private double _ambientParticleCooldown;

    // 定时器、托盘与反重力监控
    private readonly DispatcherTimer _aiTimer = new();
    private readonly DispatcherTimer _bubbleHideTimer = new();
    private readonly DispatcherTimer _monitorHideTimer = new();
    private readonly DispatcherTimer _pomodoroTimer = new();
    private readonly DispatcherTimer _drinkTimer = new();
    private readonly AntigravityMonitor _agMonitor = new();
    private AntigravityUsageSnapshot? _lastUsageSnap;
    private bool _isMonitorRefreshing;
    private bool _isMouseOverMonitor;
    private string _lastSeenReplySignature = string.Empty;
    private bool _replyWatcherInitialized;
    private bool _isReplyChecking;
    private bool _pomodoroActive;
    private DateTime _pomodoroEndAt;

    private WinForms.NotifyIcon? _notifyIcon;
    private Drawing.Icon? _trayIconHandle;
    private System.Windows.Controls.ContextMenu? _wpfMenu;

    private static readonly Geometry StarGeometry =
        Geometry.Parse("M 0,-10 L 2.5,-2.5 L 10,0 L 2.5,2.5 L 0,10 L -2.5,2.5 L -10,0 L -2.5,-2.5 Z");

    private static readonly Geometry HeartGeometry =
        Geometry.Parse("M 0,7 C -8,1 -10,-6 -4,-9 C -1,-10 0,-7 0,-5 C 0,-7 1,-10 4,-9 C 10,-6 8,1 0,7 Z");

    public MainWindow()
    {
        InitializeComponent();

        _state = PetState.Load();
        Topmost = _state.Topmost;

        LoadSprites();
        LoadModel3D();
        ApplyDisplayMode(saveState: false);
        ApplyPetSize(_state.PetSize, saveState: false);
        PlaceInitialPosition();
        InitTrayIcon();
        SetMood(PetMood.Idle, durationSec: null, showLine: false);

        _aiTimer.Interval = TimeSpan.FromSeconds(18);
        _aiTimer.Tick += AiTimer_Tick;
        _aiTimer.Start();

        _bubbleHideTimer.Interval = TimeSpan.FromSeconds(5.2);
        _bubbleHideTimer.Tick += (_, _) => HideBubble();

        _monitorHideTimer.Interval = TimeSpan.FromSeconds(8.5);
        _monitorHideTimer.Tick += (_, _) =>
        {
            if (!_isMouseOverMonitor && MonCalibratePanel.Visibility != Visibility.Visible)
            {
                HideMonitorCard();
            }
        };

        _pomodoroTimer.Interval = TimeSpan.FromSeconds(1);
        _pomodoroTimer.Tick += PomodoroTimer_Tick;

        _drinkTimer.Interval = TimeSpan.FromMinutes(45);
        _drinkTimer.Tick += DrinkTimer_Tick;
        if (_state.DrinkReminderEnabled)
        {
            _drinkTimer.Start();
        }

        _workPollTimer.Interval = TimeSpan.FromSeconds(2);
        _workPollTimer.Tick += WorkPollTimer_Tick;
        _workPollTimer.Start();

        CompositionTarget.Rendering += OnRenderFrame;
        Loaded += (_, _) =>
        {
            ShowBubble(PetDialogues.Pick(PetDialogues.WelcomeLines), 6.0);
            SpawnBurst("star", 10);
            InitMusicSubsystem();
        };
    }

    private void LoadSprites()
    {
        string baseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Sprites");
        if (!Directory.Exists(baseDir)) return;

        foreach (string fullPath in Directory.GetFiles(baseDir, "*.png"))
        {
            string key = Path.GetFileNameWithoutExtension(fullPath);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(fullPath, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            _frames[key] = bmp;
        }
    }

    private void SetFrame(string key)
    {
        if (_currentFrameKey == key) return;

        if (_frames.TryGetValue(key, out var bmp))
        {
            PetImage.Source = bmp;
            _currentFrameKey = key;
            return;
        }

        // 回退策略：如 drag 不存在则回退 angry（高冷嫌弃“快放我下来！”），再回退 baseKey / idle
        string baseKey = _mood.ToString().ToLowerInvariant();
        if (baseKey == "drag" && _frames.TryGetValue("angry", out var dragFallback))
        {
            PetImage.Source = dragFallback;
            _currentFrameKey = "angry";
        }
        else if (_frames.TryGetValue(baseKey, out var moodBmp))
        {
            PetImage.Source = moodBmp;
            _currentFrameKey = baseKey;
        }
        else if (_frames.TryGetValue("idle", out var idleBmp))
        {
            PetImage.Source = idleBmp;
            _currentFrameKey = "idle";
        }
    }

    private void LoadModel3D()
    {
        try
        {
            string modelDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Model3D");
            // 优先加载 Blender 导出的 26 根多骨架实时动画模型（HMD4）
            _rigPlayer = HakimiRigPlayer.TryLoad(modelDir);
            if (_rigPlayer != null)
            {
                PetModelVisual.Content = _rigPlayer.Model;
                _workDesk = new WorkDesk3D();
                _workDesk.SetProgress(0);
                WorkDeskVisual.Content = null;

                _musicProps = new MusicProps3D();
                _musicProps.SetDeckProgress(0);
                HeadPropsVisual.Content = _musicProps.HeadPropsGroup;
                DjDeckVisual.Content = null;

                _has3DModel = true;
                return;
            }

            // 兼容回退：静态减面模型（HMD3）
            string binPath = Path.Combine(modelDir, "hakimi_mesh.bin");
            string texPath = Path.Combine(modelDir, "hakimi_albedo.jpg");
            if (!File.Exists(binPath) || !File.Exists(texPath))
            {
                _has3DModel = false;
                return;
            }

            using var fs = File.OpenRead(binPath);
            using var br = new BinaryReader(fs);
            uint magic = br.ReadUInt32();
            if (magic != 0x33444D48u) // "HMD3"
            {
                App.LogCrash("LoadModel3D", new InvalidDataException($"Invalid HMD3 magic: 0x{magic:X8}"));
                return;
            }

            int vertCount = br.ReadInt32();
            int triCount = br.ReadInt32();

            var positions = new Point3DCollection(vertCount);
            for (int i = 0; i < vertCount; i++)
            {
                positions.Add(new Point3D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
            }

            var normals = new Vector3DCollection(vertCount);
            for (int i = 0; i < vertCount; i++)
            {
                normals.Add(new Vector3D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
            }

            var uvs = new PointCollection(vertCount);
            for (int i = 0; i < vertCount; i++)
            {
                uvs.Add(new WpfPoint(br.ReadSingle(), br.ReadSingle()));
            }

            var indices = new Int32Collection(triCount * 3);
            for (int i = 0; i < triCount * 3; i++)
            {
                indices.Add(br.ReadInt32());
            }

            var mesh = new MeshGeometry3D
            {
                Positions = positions,
                Normals = normals,
                TextureCoordinates = uvs,
                TriangleIndices = indices
            };
            mesh.Freeze();

            var albedo = new BitmapImage();
            albedo.BeginInit();
            albedo.UriSource = new Uri(texPath, UriKind.Absolute);
            albedo.CacheOption = BitmapCacheOption.OnLoad;
            albedo.EndInit();
            albedo.Freeze();

            var brush = new ImageBrush(albedo)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                TileMode = TileMode.None,
                Stretch = Stretch.Fill
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            brush.Freeze();

            var frontMat = new DiffuseMaterial(brush);
            frontMat.Freeze();

            var geoModel = new GeometryModel3D(mesh, frontMat)
            {
                BackMaterial = frontMat
            };
            geoModel.Freeze();

            PetModelVisual.Content = geoModel;
            _has3DModel = true;
        }
        catch (Exception ex)
        {
            _has3DModel = false;
            App.LogCrash("LoadModel3D", ex);
        }
    }

    private void ApplyDisplayMode(bool saveState = true)
    {
        _is3DActive = _has3DModel && _state.Use3DMode;
        PetViewport3D.Visibility = _is3DActive ? Visibility.Visible : Visibility.Collapsed;
        Pet2DContainer.Visibility = _is3DActive ? Visibility.Collapsed : Visibility.Visible;

        if (_is3DActive)
        {
            _facing = 1.0;
            if (_deskStage is WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk or WorkDeskStage.StandingUp && _workDesk != null)
            {
                WorkDeskVisual.Content = _workDesk.ModelGroup;
                _workDesk.SetProgress(EaseInOut(_deskProgress));
            }
        }
        else
        {
            WorkDeskVisual.Content = null;
            if (_deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk)
            {
                // 2D 形态无需走入过程，直接收敛为原地坐桌写代码稳态
                _deskStage = WorkDeskStage.WorkingAtDesk;
                _deskProgress = 1.0;
                _hasMoveTarget = false;
                _isFalling = false;
                SetMood(PetMood.Work, null, false);
            }
            else if (_deskStage is WorkDeskStage.StandingUp or WorkDeskStage.WalkingOut)
            {
                _deskStage = WorkDeskStage.None;
                _deskProgress = 0;
                _hasPreWorkPos = false;
                SetMood(_postWorkMood, null, false);
            }
        }

        UpdateBubblePlacement();
        if (saveState)
        {
            _state.Save();
        }
    }

    private void ApplyPetSize(int size, bool saveState = true)
    {
        _state.PetSize = size;
        Width = Math.Max(size + 240, 320);
        Height = size + 295; // 留足顶部双轨道 HUD 与底部音乐歌词胶囊空间
        PetImage.Width = size;
        PetImage.Height = size;
        Pet2DContainer.Width = size;
        Pet2DContainer.Height = size;

        double vpSize = size * 1.14;
        PetViewport3D.Width = vpSize;
        PetViewport3D.Height = vpSize;

        double haloW = size * 0.48;
        double haloH = Math.Max(12, size * 0.072);
        ShadowHalo.Width = haloW;
        ShadowHalo.Height = haloH;
        HaloScale.CenterX = haloW / 2.0;
        HaloScale.CenterY = haloH / 2.0;

        ClampToWorkArea();
        UpdateBubblePlacement();

        if (saveState)
        {
            _state.Save();
        }
    }

    private static double EaseInOut(double x)
    {
        double c = Math.Clamp(x, 0.0, 1.0);
        return c < 0.5 ? 2 * c * c : 1 - Math.Pow(-2 * c + 2, 2) / 2;
    }

    private void PlaceInitialPosition()
    {
        var wa = SystemParameters.WorkArea;
        if (_state.LastLeft.HasValue && _state.LastTop.HasValue)
        {
            Left = _state.LastLeft.Value;
            Top = _state.LastTop.Value;
        }
        else
        {
            Left = wa.Right - Width + 40;
            Top = wa.Bottom - Height;
        }
        ClampToWorkArea();
    }

    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        double padX = (Width - PetImage.Width) * 0.42;
        double minLeft = wa.Left - padX;
        double maxLeft = wa.Right - Width + padX;
        double minTop = wa.Top - 20;
        double maxTop = wa.Bottom - Height + 16;

        if (maxLeft < minLeft) maxLeft = minLeft;
        if (maxTop < minTop) maxTop = minTop;

        Left = Math.Clamp(Left, minLeft, maxLeft);
        Top = Math.Clamp(Top, minTop, maxTop);
    }

    private void ResetToBottomRight()
    {
        var wa = SystemParameters.WorkArea;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Left = wa.Right - Width + 40;
        Top = wa.Bottom - Height;
        _isFalling = false;
        _vx = 0;
        _vy = 0;
        _hasMoveTarget = false;
        ClampToWorkArea();
        UpdateBubblePlacement();
        ShowBubble("呼啦！本喵闪现回角落啦~", 3.5);
        SpawnBurst("star", 8);
    }

    private void SetMood(PetMood mood, double? durationSec = null, bool showLine = true, string? customLine = null)
    {
        _mood = mood;
        _animAccum = 0;
        _animStep = 0;
        _blinkTimeLeft = 0;
        _pendingDoubleBlink = false;
        SetFrame(mood.ToString().ToLowerInvariant());

        _moodRevertAt = durationSec.HasValue
            ? DateTime.UtcNow.AddSeconds(durationSec.Value)
            : DateTime.MaxValue;

        if (customLine != null)
        {
            ShowBubble(customLine, 5.2);
        }
        else if (showLine)
        {
            string line = mood switch
            {
                PetMood.Happy => PetDialogues.Pick(PetDialogues.HappyLines),
                PetMood.Angry => PetDialogues.Pick(PetDialogues.AngryLines),
                PetMood.Work => PetDialogues.Pick(PetDialogues.WorkLines),
                PetMood.Sleep => PetDialogues.Pick(PetDialogues.SleepLines),
                PetMood.Drag => PetDialogues.Pick(PetDialogues.DragLines),
                _ => PetDialogues.Pick(PetDialogues.IdleLines)
            };
            ShowBubble(line, mood == PetMood.Drag ? 3.5 : 5.2);
        }
    }

    private void TriggerSquash(double impulse)
    {
        _squashVelocity += impulse;
    }

    private void AddAffinity(int delta)
    {
        string oldTitle = _state.GetLevelTitle();
        _state.Affinity = Math.Max(0, _state.Affinity + delta);
        _state.Save();
        string newTitle = _state.GetLevelTitle();
        if (oldTitle != newTitle)
        {
            ShowBubble($"叮！好感度升级啦：{newTitle}！继续贴贴~", 6.0);
            SpawnBurst("heart", 10);
            SpawnBurst("star", 10);
        }
    }

    // ==================== 聊天气泡 ====================
    private void UpdateBubblePlacement()
    {
        var wa = SystemParameters.WorkArea;
        double petCenterX = Left + Width / 2.0;
        double spaceRight = wa.Right - petCenterX;
        double spaceLeft = petCenterX - wa.Left;

        // 靠近右边缘时气泡向左偏，靠近左边缘时向右偏，避免越界且不挡猫耳和脸
        double marginTop = Math.Max(10, Height - PetImage.Height - 156);
        if (_is3DActive && _deskProgress > 0.5)
        {
            marginTop += 34;
        }
        if (spaceRight < 150)
        {
            BubbleBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            BubbleBorder.Margin = new Thickness(12, marginTop, 28, 0);
        }
        else if (spaceLeft < 150)
        {
            BubbleBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            BubbleBorder.Margin = new Thickness(28, marginTop, 12, 0);
        }
        else
        {
            BubbleBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            BubbleBorder.Margin = new Thickness(16, marginTop, 16, 0);
        }
    }

    private void ShowBubble(string text, double seconds = 5.0, bool force = false)
    {
        if (_state.MuteBubbles && !force) return;
        // 若监控卡片正在显示且非强制提醒，避免两个面板叠在一起打架
        if (MonitorCard.Visibility == Visibility.Visible && !force) return;
        if (force && MonitorCard.Visibility == Visibility.Visible) HideMonitorCard();

        UpdateBubblePlacement();
        BubbleText.Text = text;
        BubbleBorder.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        BubbleBorder.BeginAnimation(OpacityProperty, fadeIn);

        _bubbleHideTimer.Stop();
        _bubbleHideTimer.Interval = TimeSpan.FromSeconds(seconds);
        _bubbleHideTimer.Start();
    }

    private void HideBubble()
    {
        _bubbleHideTimer.Stop();
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(280));
        fadeOut.Completed += (_, _) =>
        {
            if (BubbleBorder.Opacity <= 0.05)
            {
                BubbleBorder.Visibility = Visibility.Collapsed;
            }
        };
        BubbleBorder.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void BubbleBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HideBubble();
        e.Handled = true;
    }

    // ==================== 反重力实时监控 HUD 卡片 ====================
    private async System.Threading.Tasks.Task ShowMonitorCardAsync(bool forceOpen = true)
    {
        if (forceOpen)
        {
            HideBubble();
            MonitorCard.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            MonitorCard.BeginAnimation(OpacityProperty, fadeIn);
            _monitorHideTimer.Stop();
            _monitorHideTimer.Interval = TimeSpan.FromSeconds(8.5);
            _monitorHideTimer.Start();
        }

        if (_isMonitorRefreshing) return;
        _isMonitorRefreshing = true;
        try
        {
            var snap = await System.Threading.Tasks.Task.Run(() => _agMonitor.ReadLatest(_state));
            _lastUsageSnap = snap;
            if (!string.IsNullOrEmpty(snap.FinalReplySignature))
            {
                _lastSeenReplySignature = snap.FinalReplySignature;
                _replyWatcherInitialized = true;
            }
            RenderMonitorCard(snap);
        }
        finally
        {
            _isMonitorRefreshing = false;
        }
    }

    private void RenderMonitorCard(AntigravityUsageSnapshot snap)
    {
        double barTrackW = 254.0;
        bool isClaude = string.Equals(snap.ActivePoolKey, "claude", StringComparison.OrdinalIgnoreCase);

        // 1a/1b. 动态显示当前底层模型所属配额池（Gemini / Claude）及专属渐变色
        Mon5hLabel.Text = $"5h 额度 ({snap.ActivePoolLabel})";
        MonWeeklyLabel.Text = $"周额度 ({snap.ActivePoolLabel})";

        double q5Pct = Math.Clamp(snap.FiveHourRemainingPct, 0.0, 100.0);
        Mon5hText.Text = snap.HasData ? $"剩余 {q5Pct:0.0}% · 剩 {snap.FiveHourResetInText}" : "-";
        Mon5hText.Foreground = new SolidColorBrush(isClaude
            ? WpfColor.FromRgb(255, 210, 138)
            : WpfColor.FromRgb(140, 238, 192));
        Mon5hBar.Width = snap.HasData ? Math.Max(4.0, barTrackW * (q5Pct / 100.0)) : 4.0;
        Mon5hBar.Background = isClaude
            ? new LinearGradientBrush(WpfColor.FromRgb(255, 186, 92), WpfColor.FromRgb(255, 134, 102), 0)
            : new LinearGradientBrush(WpfColor.FromRgb(76, 217, 155), WpfColor.FromRgb(88, 212, 245), 0);

        double qwPct = Math.Clamp(snap.WeeklyRemainingPct, 0.0, 100.0);
        MonWeeklyText.Text = snap.HasData ? $"剩余 {qwPct:0.0}% · 剩 {snap.WeeklyResetInText}" : "-";
        MonWeeklyText.Foreground = new SolidColorBrush(isClaude
            ? WpfColor.FromRgb(255, 184, 146)
            : WpfColor.FromRgb(231, 191, 255));
        MonWeeklyBar.Width = snap.HasData ? Math.Max(4.0, barTrackW * (qwPct / 100.0)) : 4.0;
        if (isClaude)
        {
            MonWeeklyBar.Background = new LinearGradientBrush(
                WpfColor.FromRgb(245, 158, 92), WpfColor.FromRgb(236, 108, 118), 0);
        }
        else
        {
            var g = new LinearGradientBrush { StartPoint = new WpfPoint(0, 0), EndPoint = new WpfPoint(1, 0) };
            g.GradientStops.Add(new GradientStop(WpfColor.FromRgb(139, 174, 255), 0));
            g.GradientStops.Add(new GradientStop(WpfColor.FromRgb(212, 156, 255), 0.6));
            g.GradientStops.Add(new GradientStop(WpfColor.FromRgb(255, 163, 216), 1));
            MonWeeklyBar.Background = g;
        }

        // 2. 当前对话 Token 数
        MonTotalTokText.Text = snap.HasData ? AntigravityMonitor.FormatTokens(snap.TotalTokens) : "-";
        MonTokDetailText.Text = snap.HasData
            ? $"新入 {AntigravityMonitor.FormatTokens(snap.InputTokens)} · 缓存 {AntigravityMonitor.FormatTokens(snap.CacheReadTokens)} · 输出 {AntigravityMonitor.FormatTokens(snap.OutputTokens)}"
            : snap.Note;

        // 3. 当前上下文占用（按模型自动切换 512K / 840K）+ 动态三色预警
        double ctxPct = snap.ContextWindowTokens > 0
            ? Math.Clamp((double)snap.ContextTokens / snap.ContextWindowTokens * 100.0, 0.0, 100.0)
            : 0.0;
        string winText = AntigravityMonitor.FormatWindowTokens(snap.ContextWindowTokens);
        MonContextText.Text = snap.HasData
            ? $"{AntigravityMonitor.FormatTokens(snap.ContextTokens)} / {winText} ({ctxPct:0.0}%)"
            : "-";
        MonContextBar.Width = snap.HasData ? Math.Max(4.0, barTrackW * (ctxPct / 100.0)) : 4.0;
        MonContextBar.Background = new SolidColorBrush(
            ctxPct >= 80 ? WpfColor.FromRgb(255, 107, 122)
            : ctxPct >= 50 ? WpfColor.FromRgb(250, 198, 95)
            : WpfColor.FromRgb(103, 214, 168));

        // 4. 缓存命中率
        double hitPct = Math.Clamp(snap.CacheHitRatePct, 0.0, 100.0);
        MonCacheHitText.Text = snap.HasData ? $"{hitPct:0.0}%" : "-";
        MonCacheBar.Width = snap.HasData ? Math.Max(4.0, barTrackW * (hitPct / 100.0)) : 4.0;

        // 5. 折算价格（$ 与 ¥ + 缓存省钱徽章）
        if (snap.HasData)
        {
            double cny = AntigravityMonitor.ToCny(snap.SessionCostUsd);
            MonCostText.Text = $"${snap.SessionCostUsd:0.00} (¥{cny:0.0})";
            MonSavedText.Text = $"省 ${snap.SessionSavedUsd:0.00}";
            MonFooterText.Text = $"{snap.ActiveModel} · {snap.ShortId} · {snap.StepsCount}步 · {snap.ActivePoolLabel} 5h¥{AntigravityMonitor.ToCny(snap.FiveHourCostUsd):0.0}/周¥{AntigravityMonitor.ToCny(snap.WeeklyCostUsd):0}";
            MonFooterText.ToolTip = string.IsNullOrWhiteSpace(snap.RawModelCode)
                ? snap.ActiveModel
                : $"底层模型代号：{snap.RawModelCode}\n配额池：{snap.ActivePoolLabel}";
        }
        else
        {
            MonCostText.Text = "-";
            MonSavedText.Text = "省 -";
            MonFooterText.Text = snap.Note;
            MonFooterText.ToolTip = null;
        }
    }

    private void HideMonitorCard()
    {
        _monitorHideTimer.Stop();
        MonCalibratePanel.Visibility = Visibility.Collapsed;
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220));
        fadeOut.Completed += (_, _) =>
        {
            if (MonitorCard.Opacity <= 0.05)
            {
                MonitorCard.Visibility = Visibility.Collapsed;
            }
        };
        MonitorCard.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void MonitorCard_MouseEnter(object sender, WpfMouseEventArgs e)
    {
        _isMouseOverMonitor = true;
        _monitorHideTimer.Stop();
    }

    private void MonitorCard_MouseLeave(object sender, WpfMouseEventArgs e)
    {
        _isMouseOverMonitor = false;
        if (MonitorCard.Visibility == Visibility.Visible && MonCalibratePanel.Visibility != Visibility.Visible)
        {
            _monitorHideTimer.Stop();
            _monitorHideTimer.Interval = TimeSpan.FromSeconds(4.5);
            _monitorHideTimer.Start();
        }
    }

    private async void BtnMonRefresh_Click(object sender, RoutedEventArgs e)
    {
        await ShowMonitorCardAsync(forceOpen: true);
    }

    private void BtnMonCalibrate_Click(object sender, RoutedEventArgs e)
    {
        bool show = MonCalibratePanel.Visibility != Visibility.Visible;
        MonCalibratePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            _monitorHideTimer.Stop();
            bool isClaude = string.Equals(_lastUsageSnap?.ActivePoolKey, "claude", StringComparison.OrdinalIgnoreCase);
            double cur5h = _lastUsageSnap?.FiveHourRemainingPct
                ?? (isClaude ? _state.ClaudeFiveHourQuotaBaselinePct : _state.FiveHourQuotaBaselinePct);
            double curWeek = _lastUsageSnap?.WeeklyRemainingPct
                ?? (isClaude ? _state.ClaudeWeeklyQuotaBaselinePct : _state.WeeklyQuotaBaselinePct);
            MonCal5hPct.Text = $"{cur5h:0.#}";
            MonCal5hReset.Text = AntigravityMonitor.FormatResetIn(isClaude ? _state.ClaudeFiveHourQuotaResetAtUtc : _state.FiveHourQuotaResetAtUtc);
            MonCalWeekPct.Text = $"{curWeek:0.#}";
            MonCalWeekReset.Text = AntigravityMonitor.FormatResetIn(isClaude ? _state.ClaudeWeeklyQuotaResetAtUtc : _state.WeeklyQuotaResetAtUtc);
            MonCal5hPct.Focus();
            MonCal5hPct.SelectAll();
        }
    }

    private void BtnMonCalibrateSave_Click(object sender, RoutedEventArgs e)
    {
        CommitQuotaCalibration();
    }

    private void MonCalibrateInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitQuotaCalibration();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            MonCalibratePanel.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private async void CommitQuotaCalibration()
    {
        double? p5 = null;
        double? pw = null;
        TimeSpan? r5 = null;
        TimeSpan? rw = null;

        string raw5 = MonCal5hPct.Text.Trim().TrimEnd('%');
        if (!string.IsNullOrEmpty(raw5) && double.TryParse(raw5, out double v5)) p5 = v5;

        string rawW = MonCalWeekPct.Text.Trim().TrimEnd('%');
        if (!string.IsNullOrEmpty(rawW) && double.TryParse(rawW, out double vw)) pw = vw;

        if (AntigravityMonitor.TryParseResetDuration(MonCal5hReset.Text, out var ts5)) r5 = ts5;
        if (AntigravityMonitor.TryParseResetDuration(MonCalWeekReset.Text, out var tsW)) rw = tsW;

        if (p5.HasValue || pw.HasValue || r5.HasValue || rw.HasValue)
        {
            string poolKey = _lastUsageSnap?.ActivePoolKey ?? "gemini";
            bool isClaude = string.Equals(poolKey, "claude", StringComparison.OrdinalIgnoreCase);
            double cur5hCost = _lastUsageSnap?.FiveHourCostUsd
                ?? Math.Max(0, isClaude ? _state.ClaudeFiveHourQuotaBaselineCostUsd : _state.FiveHourQuotaBaselineCostUsd);
            double curWeekCost = _lastUsageSnap?.WeeklyCostUsd
                ?? Math.Max(0, isClaude ? _state.ClaudeWeeklyQuotaBaselineCostUsd : _state.WeeklyQuotaBaselineCostUsd);
            _agMonitor.CalibrateQuotas(_state, p5, r5, pw, rw, cur5hCost, curWeekCost, poolKey);
            MonCalibratePanel.Visibility = Visibility.Collapsed;
            await ShowMonitorCardAsync(forceOpen: true);
        }
        else
        {
            MonCal5hPct.SelectAll();
        }
    }

    private void BtnMonClose_Click(object sender, RoutedEventArgs e)
    {
        HideMonitorCard();
    }

    // ==================== 60fps 渲染与物理 ====================
    private void OnRenderFrame(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs rea) return;

        double dt = _lastFrameTime == TimeSpan.Zero
            ? 1.0 / 60.0
            : (rea.RenderingTime - _lastFrameTime).TotalSeconds;
        _lastFrameTime = rea.RenderingTime;
        if (dt <= 0) return;
        dt = Math.Min(dt, 0.05);
        _elapsed += dt;

        // 状态自动回正
        if (!_isDragging && DateTime.UtcNow >= _moodRevertAt)
        {
            SetMood(PetMood.Idle, durationSec: null, showLine: false);
        }

        // 1. 反重力呼吸悬浮与姿态微动
        double bobSpeed = _mood switch
        {
            PetMood.Sleep => 1.35,
            PetMood.Happy => 3.2,
            PetMood.Angry => 5.5,
            PetMood.Work => 2.6,
            _ => 2.1
        };
        double bobAmp = _mood switch
        {
            PetMood.Sleep => 3.0,
            PetMood.Drag => 1.0,
            PetMood.Work => 1.8,
            _ => _state.MoveMode == MovementMode.AntiGravityFloat ? 5.2 : 1.6
        };

        double bobY = _isDragging || _isFalling ? 0 : Math.Sin(_elapsed * bobSpeed) * bobAmp;
        bool isWalking = _hasMoveTarget && !_isDragging && !_isFalling && _mood == PetMood.Idle;
        bool isDeskWalk = _deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.WalkingOut;
        if (isWalking || isDeskWalk)
        {
            // 轻盈迈步时的克制小起伏
            bobY += -Math.Abs(Math.Sin(_elapsed * 6.5)) * (_state.MoveMode == MovementMode.TaskbarPatrol || isDeskWalk ? 3.2 : 1.8);
        }
        double jitterX = _mood == PetMood.Angry ? Math.Sin(_elapsed * 32.0) * 1.1 : 0;

        // 克制顺滑的微弹性弹簧（去油版，不夸张拉扯）
        const double springK = 210.0;
        const double damping = 18.0;
        double force = -springK * _squashOffset - damping * _squashVelocity;
        _squashVelocity += force * dt;
        _squashOffset += _squashVelocity * dt;

        // 真实阻尼单摆物理：被拎起后脖颈时下半身随惯性自然悠荡回摆
        if (_isDragging)
        {
            double accel = -46.0 * _dragSwingRightDeg - 5.2 * _dragSwingVel;
            _dragSwingVel += accel * dt;
            _dragSwingRightDeg = Math.Clamp(_dragSwingRightDeg + _dragSwingVel * dt, -24.0, 24.0);
            _dragStretch += (1.0 - _dragStretch) * Math.Min(1.0, dt * 10.0);
        }
        else
        {
            _dragSwingRightDeg *= Math.Pow(0.02, dt);
            _dragSwingVel *= Math.Pow(0.02, dt);
            _dragStretch *= Math.Pow(0.01, dt);
        }

        double breathe = 1.0 + Math.Sin(_elapsed * bobSpeed * 0.9) * 0.008;
        bool is2DDeskWork = !_is3DActive && (_mood == PetMood.Work || _deskStage == WorkDeskStage.WorkingAtDesk);
        double scaleY = is2DDeskWork ? 1.0 : Math.Clamp(breathe - _squashOffset, 0.92, 1.08);
        double scaleX = is2DDeskWork ? 1.0 : Math.Clamp((1.0 / breathe) + _squashOffset * 0.85, 0.92, 1.09);

        if (_isDragging && !_is3DActive)
        {
            // 被拎后颈时微微变“长条猫”
            scaleX *= 1.0 - 0.045 * _dragStretch;
            scaleY *= 1.0 + 0.055 * _dragStretch;
        }

        if (!_is3DActive)
        {
            if (is2DDeskWork)
            {
                _facing = 1.0;
            }
            else if (isDeskWalk)
            {
                double destX = _deskStage == WorkDeskStage.WalkingToDesk ? _deskTargetLeft : _walkOutLeft;
                _facing = destX >= Left ? 1.0 : -1.0;
            }
        }

        PetScale.ScaleX = scaleX * _facing;
        PetScale.ScaleY = scaleY;
        PetTranslate.X = is2DDeskWork ? 0.0 : jitterX;
        PetTranslate.Y = is2DDeskWork ? 0.0 : bobY;

        // 倾角平滑阻尼（2D 坐桌稳如泰山；2D 拖拽时绕后颈顺时针为正，底部向左摆，因此取 -_dragSwingRightDeg）
        if (_isDragging)
        {
            _currentAngle = -_dragSwingRightDeg;
            _targetAngle = _currentAngle;
        }
        else if (is2DDeskWork)
        {
            _targetAngle = 0;
            _currentAngle = 0;
        }
        else
        {
            _targetAngle = _mood switch
            {
                PetMood.Sleep => Math.Sin(_elapsed * 1.0) * 1.5,
                PetMood.Happy => Math.Sin(_elapsed * 2.8) * 1.8,
                PetMood.Angry => Math.Sin(_elapsed * 14.0) * 1.5,
                _ => Math.Sin(_elapsed * 1.4) * 1.0
            };
            _currentAngle += (_targetAngle - _currentAngle) * Math.Min(1.0, dt * 11.0);
        }
        PetRotate.Angle = _currentAngle;

        // 底部极简淡影随高度轻微变化（坐桌或悬空被拎起时淡出隐藏）
        double haloRatio = 1.0 - (bobY / 70.0);
        HaloScale.ScaleX = Math.Clamp(haloRatio, 0.88, 1.08);
        HaloScale.ScaleY = Math.Clamp(haloRatio, 0.88, 1.08);
        double deskHide = (is2DDeskWork || _isDragging) ? 0.0 : Math.Clamp(1.0 - _deskProgress * 1.4, 0.0, 1.0);
        ShadowHalo.Opacity = Math.Clamp(0.45 + (bobY / 48.0) * 0.16, 0.25, 0.65) * deskHide;

        // 2. 重力掉落、工作演出与自主移动
        UpdateWorkDeskStage(dt);
        UpdateWindowMovement(dt);
        UpdateMusicRhythmFrame(dt);

        if (_is3DActive)
        {
            Update3DPose(dt, bobY, scaleX, scaleY, isWalking);
        }
        else
        {
            // 2.5 逐帧动作差分与自然眨眼
            UpdateSpriteAnimation(dt);
            if (_state.MusicLinkEnabled && IsEffectiveMusicPlaying() && _mood != PetMood.Work && !_isDragging)
            {
                double bScale = 1.0 + _lastAudioMetrics.BeatPulse * (_isMusicHypeVisual ? 0.042 : 0.018);
                PetScale.ScaleX *= bScale;
                PetScale.ScaleY *= (2.0 - bScale) * 0.5 + bScale * 0.5;
                PetRotate.Angle += Math.Sin(_elapsed * (_isMusicHypeVisual ? 5.6 : 2.1)) * (_isMusicHypeVisual ? 3.2 : 1.5);
            }
        }

        // 3. 持续环境粒子（打盹 Zzz、搬砖星屑、炸毛火花）
        UpdateAmbientParticles(dt);

        // 4. 粒子物理更新
        UpdateParticles(dt);
    }

    private void Update3DPose(double dt, double bobY, double scaleX, double scaleY, bool isWalking)
    {
        // 自动展示转圈
        if (_state.AutoSpin3D && !_isOrbiting && !_isDragging)
        {
            _userYawDeg = (_userYawDeg + 34.0 * dt) % 360.0;
        }

        // 摸头开心转圈衰减
        if (_spinBurstDeg > 0.1)
        {
            double step = Math.Max(140.0 * dt, _spinBurstDeg * Math.Min(1.0, dt * 6.5));
            _spinBurstDeg = Math.Max(0, _spinBurstDeg - step);
        }
        else
        {
            _spinBurstDeg = 0;
        }

        // 轻跃物理
        if (_jumpOffset > 0 || Math.Abs(_jumpVel) > 0.001)
        {
            _jumpVel -= 2.2 * dt;
            _jumpOffset += _jumpVel * dt;
            if (_jumpOffset <= 0)
            {
                _jumpOffset = 0;
                _jumpVel = 0;
            }
        }

        double targetX = _userPitchDeg;
        double targetY = _userYawDeg + _spinBurstDeg;
        double targetZ = 0;

        // 3D 视线跟随鼠标（进入工作模式后专注盯屏，不再追踪鼠标）
        if (_state.FollowMouse3D && !_isDragging && !_isOrbiting && !_state.AutoSpin3D
            && _mood != PetMood.Sleep && _mood != PetMood.Work
            && _deskStage is WorkDeskStage.None)
        {
            var rawMouse = WinForms.Control.MousePosition;
            var mouseDip = ScreenToDip(new WpfPoint(rawMouse.X, rawMouse.Y));
            double cx = Left + Width * 0.5;
            double cy = Top + Height - PetViewport3D.Height * 0.56;
            double dx = mouseDip.X - cx;
            double dy = mouseDip.Y - cy;
            targetY += Math.Clamp(dx / 18.0, -24.0, 24.0);
            targetX += Math.Clamp(dy / 36.0, -10.0, 12.0);
        }
        else if (_deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.WalkingOut)
        {
            // 侧身面向移动方向迈步走路
            double destX = _deskStage == WorkDeskStage.WalkingToDesk ? _deskTargetLeft : _walkOutLeft;
            targetY += destX >= Left ? 42.0 : -42.0;
        }

        // 情绪姿态叠加
        switch (_mood)
        {
            case PetMood.Angry:
                targetY += Math.Sin(_elapsed * 30.0) * 9.5;
                targetZ += Math.Sin(_elapsed * 22.0) * 3.0;
                break;
            case PetMood.Work:
                targetX += 6.5;
                targetY += Math.Sin(_elapsed * 1.8) * 1.5;
                break;
            case PetMood.Sleep:
                targetX += 11.0;
                targetZ += 4.5 + Math.Sin(_elapsed * 1.1) * 1.8;
                break;
            case PetMood.Happy:
                targetZ += Math.Sin(_elapsed * 4.0) * 3.0;
                break;
            case PetMood.Drag:
                // WPF 3D 绕 +Z 正转时，底部 (0,-1,0) 转向 +X 右侧，直接用 +_dragSwingRightDeg 与 2D 惯性一致
                targetZ += _dragSwingRightDeg;
                targetX -= 3.5;
                break;
            default:
                targetY += Math.Sin(_elapsed * 0.85) * 4.0;
                if (isWalking)
                {
                    targetZ += Math.Sin(_elapsed * 6.5) * 2.2;
                }
                break;
        }

        // 音乐实时节拍姿态叠加（燃曲点头轻跃 / 慢歌温柔摇摆）
        bool musicPlaying = _state.MusicLinkEnabled && IsEffectiveMusicPlaying() && !_isDragging && _mood is not (PetMood.Angry or PetMood.Sleep);
        double musicSpeedMult = 1.0;
        if (musicPlaying)
        {
            double beat = _lastAudioMetrics.BeatPulse;
            if (_isMusicHypeVisual)
            {
                targetX += beat * (_isDjDeckActive ? 5.2 : 9.5);
                targetZ += Math.Sin(_elapsed * 4.6) * (_isDjDeckActive ? 2.2 : 4.2);
                if (_deskStage == WorkDeskStage.None && _mood != PetMood.Work && !_isDjDeckActive)
                {
                    targetY += Math.Sin(_elapsed * 2.3) * 9.0;
                }
                else if (_isDjDeckActive)
                {
                    // DJ 搓盘模式保持上半身稳对打碟台，只做克制小幅摇摆避免双手晃离转盘
                    targetY += Math.Sin(_elapsed * 2.1) * 3.0;
                }
                musicSpeedMult = 1.12 + Math.Clamp(_lastAudioMetrics.Energy * 0.22, 0, 0.22);
            }
            else
            {
                targetX += beat * 3.6;
                targetZ += Math.Sin(_elapsed * 1.85) * 3.4;
                musicSpeedMult = 0.96 + beat * 0.08;
            }
        }

        double lerp = Math.Min(1.0, dt * 8.5);
        _curRotX += (targetX - _curRotX) * lerp;
        _curRotY += (targetY - _curRotY) * lerp;
        _curRotZ += (targetZ - _curRotZ) * lerp;

        Pet3DRotX.Angle = _curRotX;
        Pet3DRotY.Angle = _curRotY;
        Pet3DRotZ.Angle = _curRotZ;

        // 办公桌与 DJ 台使用独立实拍对齐参数，互不干扰
        double deskScaleBoost = 1.0 + 0.14 * _deskProgress + 0.08 * _djDeckProgress;
        double s = (1.0 + ((scaleY - 1.0) * 0.7)) * deskScaleBoost * (1.0 + 0.045 * _dragStretch);
        double sx = (1.0 + ((scaleX - 1.0) * 0.7)) * deskScaleBoost * (1.0 - 0.035 * _dragStretch);
        Pet3DScale.ScaleX = sx;
        Pet3DScale.ScaleY = s;
        Pet3DScale.ScaleZ = (sx + s) * 0.5;

        double propStageProgress = Math.Max(_deskProgress, _djDeckProgress);
        double floatY = -(bobY / Math.Max(120.0, _state.PetSize)) * 0.9 * (1.0 - propStageProgress * 0.7);
        double deskSink = _deskProgress * 0.23 + _djDeckProgress * 0.225;
        double stageOffsetZ = -_deskProgress * 0.04 + _djDeckProgress * 0.035;
        Pet3DTranslate.OffsetX = _mood == PetMood.Angry ? Math.Sin(_elapsed * 32.0) * 0.008 : 0;
        Pet3DTranslate.OffsetY = floatY + _jumpOffset + _beatBounceOffset - deskSink;
        Pet3DTranslate.OffsetZ = stageOffsetZ;

        // 实时骨骼蒙皮 + 7 套真 3D 表情贴图 + 自动自然眨眼
        if (_rigPlayer != null)
        {
            bool deskWalking = _deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.WalkingOut;
            bool deskTyping = _deskStage is WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk;
            string targetClip = (isWalking || deskWalking) ? "walk"
                : deskTyping ? "sit_work"
                : (musicPlaying && _isDjDeckActive) ? "dj"
                : (musicPlaying && _mood == PetMood.Idle) ? "music_chill"
                : _mood switch
                {
                    PetMood.Happy => "happy",
                    PetMood.Angry => "angry",
                    PetMood.Work => "work",
                    PetMood.Chill => "chill",
                    PetMood.Sleep => "sleep",
                    PetMood.Drag => "drag",
                    _ => "idle"
                };

            string targetExpr = _state.ManualExpression != "auto"
                ? _state.ManualExpression
                : (musicPlaying && _isDjDeckActive) ? "happy"
                : (musicPlaying && _mood == PetMood.Idle) ? "chill"
                : _mood switch
                {
                    PetMood.Happy => "happy",
                    PetMood.Angry => "angry",
                    PetMood.Work => "work",
                    PetMood.Chill => "chill",
                    PetMood.Sleep => "sleep",
                    PetMood.Drag => "drag",
                    _ => "neutral"
                };

            _rigPlayer.Update(dt, targetClip, targetExpr, musicSpeedMult);
            _musicProps?.UpdateHeadTransform(_rigPlayer.HeadBoneMatrix3D);
        }
    }

    private void EnterWorkDeskSequence(string? line = null)
    {
        if (!_is3DActive)
        {
            // 2D 形态无需走过去/坐下的位移过程，直接原地切换为专属手绘坐桌写代码画面
            _hasMoveTarget = false;
            _isFalling = false;
            _deskStage = WorkDeskStage.WorkingAtDesk;
            _deskProgress = 1.0;
            UpdateBubblePlacement();
            SetMood(PetMood.Work, null, false, line ?? PetDialogues.Pick(PetDialogues.CodingEnterLines));
            return;
        }

        if (_deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk)
        {
            return;
        }

        var wa = SystemParameters.WorkArea;
        _deskTargetLeft = wa.Right - Width + 48;
        _deskTargetTop = wa.Bottom - Height + 14;

        if (!_hasPreWorkPos)
        {
            _preWorkLeft = Left;
            _preWorkTop = Top;
            _hasPreWorkPos = true;
        }

        // 若本来就站在工位旁边，先让她稍微往左边退开一点再走过去坐下，演出感更强！
        if (Math.Abs(Left - _deskTargetLeft) < 60 && _deskStage == WorkDeskStage.None)
        {
            Left = Math.Max(wa.Left + 20, _deskTargetLeft - 115);
        }

        _hasMoveTarget = false;
        _isFalling = false;
        _deskStage = WorkDeskStage.WalkingToDesk;
        SetMood(PetMood.Work, null, false, line ?? "好哒！我去电脑前坐好陪老板干活啦~");
    }

    private void ExitWorkDeskSequence(PetMood nextMood = PetMood.Idle, string? line = null)
    {
        _postWorkMood = nextMood;
        _postWorkLine = line;

        if (!_is3DActive || _deskStage == WorkDeskStage.None)
        {
            // 2D 形态直接原地退出工作态，不触发起身走出来位移
            bool wasWorking = _deskStage != WorkDeskStage.None || _mood == PetMood.Work;
            _deskStage = WorkDeskStage.None;
            _deskProgress = 0;
            _hasPreWorkPos = false;
            UpdateBubblePlacement();
            SetMood(nextMood, null, false, line ?? (wasWorking ? "呼~ 忙完收工，出来透透气啦！" : null));
            return;
        }

        var wa = SystemParameters.WorkArea;
        // 决定走出来的目标点（优先回到出发前位置；若太近则向左走 ~130px 离开工位）
        if (_hasPreWorkPos && Math.Abs(_preWorkLeft - _deskTargetLeft) >= 95)
        {
            _walkOutLeft = _preWorkLeft;
            _walkOutTop = _preWorkTop;
        }
        else
        {
            _walkOutLeft = Math.Max(wa.Left + 24, _deskTargetLeft - 135);
            _walkOutTop = wa.Bottom - Height;
        }
        _hasPreWorkPos = false;

        if (_deskStage == WorkDeskStage.WalkingToDesk)
        {
            _deskStage = WorkDeskStage.WalkingOut;
        }
        else
        {
            _deskStage = WorkDeskStage.StandingUp;
        }
    }

    private void ForceResetWorkDeskImmediate()
    {
        _deskStage = WorkDeskStage.None;
        _deskProgress = 0;
        _hasPreWorkPos = false;
        _workDesk?.SetProgress(0);
        WorkDeskVisual.Content = null;
    }

    private void UpdateWorkDeskStage(double dt)
    {
        if (!_is3DActive || _deskStage == WorkDeskStage.None || _isDragging) return;

        switch (_deskStage)
        {
            case WorkDeskStage.WalkingToDesk:
            {
                double dx = _deskTargetLeft - Left;
                double dy = _deskTargetTop - Top;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double speed = 138.0;
                if (dist <= 6.0)
                {
                    Left = _deskTargetLeft;
                    Top = _deskTargetTop;
                    _deskStage = WorkDeskStage.SittingDown;
                    _deskProgress = 0.0;
                    if (_workDesk != null)
                    {
                        _workDesk.SetProgress(0);
                        WorkDeskVisual.Content = _workDesk.ModelGroup;
                    }
                    ClampToWorkArea();
                }
                else
                {
                    double step = Math.Min(dist, speed * dt);
                    Left += (dx / dist) * step;
                    Top += (dy / dist) * step;
                    ClampToWorkArea();
                }
                break;
            }
            case WorkDeskStage.SittingDown:
            {
                _deskProgress = Math.Min(1.0, _deskProgress + dt / 0.58);
                _workDesk?.SetProgress(EaseInOut(_deskProgress));
                if (_deskProgress >= 1.0)
                {
                    _deskStage = WorkDeskStage.WorkingAtDesk;
                    UpdateBubblePlacement();
                    ShowBubble(PetDialogues.Pick(PetDialogues.CodingEnterLines), 4.8);
                }
                break;
            }
            case WorkDeskStage.WorkingAtDesk:
            {
                _deskProgress = 1.0;
                _workDesk?.SetProgress(1.0);
                break;
            }
            case WorkDeskStage.StandingUp:
            {
                _deskProgress = Math.Max(0.0, _deskProgress - dt / 0.52);
                _workDesk?.SetProgress(EaseInOut(_deskProgress));
                if (_deskProgress <= 0.0)
                {
                    WorkDeskVisual.Content = null;
                    _deskStage = WorkDeskStage.WalkingOut;
                }
                break;
            }
            case WorkDeskStage.WalkingOut:
            {
                double dx = _walkOutLeft - Left;
                double dy = _walkOutTop - Top;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double speed = 138.0;
                if (dist <= 6.0)
                {
                    Left = _walkOutLeft;
                    Top = _walkOutTop;
                    _deskStage = WorkDeskStage.None;
                    _deskProgress = 0;
                    _state.LastLeft = Left;
                    _state.LastTop = Top;
                    _state.Save();
                    ClampToWorkArea();
                    UpdateBubblePlacement();
                    SetMood(_postWorkMood, null, false, _postWorkLine ?? "呼~ 忙完收工，出来透透气啦！");
                    SpawnBurst("star", 6);
                }
                else
                {
                    double step = Math.Min(dist, speed * dt);
                    Left += (dx / dist) * step;
                    Top += (dy / dist) * step;
                    ClampToWorkArea();
                }
                break;
            }
        }
    }

    private void UpdateSpriteAnimation(double dt)
    {
        bool isWalking = (_hasMoveTarget && !_isDragging && !_isFalling && _mood == PetMood.Idle)
            || (_deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.WalkingOut);
        if (isWalking)
        {
            string[] walkCycle = _frames.ContainsKey("walk_2")
                ? ["walk_1", "idle", "walk_2", "idle"]
                : ["walk", "idle"];
            double walkFps = _frames.ContainsKey("walk_2") ? 4.5 : 3.8;
            _animAccum += dt;
            if (_animAccum >= 1.0 / walkFps)
            {
                _animAccum = 0;
                _animStep = (_animStep + 1) % walkCycle.Length;
            }
            SetFrame(walkCycle[_animStep]);
            return;
        }

        if (_mood == PetMood.Work || _deskStage is WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk)
        {
            if (_frames.ContainsKey("work_desk_1"))
            {
                // 告别高频狂闪！常驻专注盯屏主图，每隔 4.8~8.5 秒温柔笑一下再继续干活
                if (_deskSmileLeft > 0)
                {
                    _deskSmileLeft -= dt;
                    SetFrame(_frames.ContainsKey("work_desk_2") ? "work_desk_2" : "work_desk_1");
                    if (_deskSmileLeft <= 0)
                    {
                        _nextDeskSmileIn = 4.8 + _rng.NextDouble() * 3.7;
                        SetFrame("work_desk_1");
                    }
                }
                else
                {
                    SetFrame("work_desk_1");
                    _nextDeskSmileIn -= dt;
                    if (_nextDeskSmileIn <= 0)
                    {
                        _deskSmileLeft = 1.15 + _rng.NextDouble() * 0.40;
                    }
                }
                return;
            }

            string wf1 = _frames.ContainsKey("work") ? "work" : "idle";
            string wf2 = _frames.ContainsKey("work_2") ? "work_2" : wf1;
            _animAccum += dt;
            if (_animAccum >= 1.0 / 2.2)
            {
                _animAccum = 0;
                _animStep = (_animStep + 1) % 2;
            }
            SetFrame(_animStep == 0 ? wf1 : wf2);
            return;
        }

        if (_mood == PetMood.Idle)
        {
            if (_blinkTimeLeft > 0)
            {
                _blinkTimeLeft -= dt;
                SetFrame("idle_blink");
                if (_blinkTimeLeft <= 0)
                {
                    SetFrame("idle");
                    if (_pendingDoubleBlink)
                    {
                        _pendingDoubleBlink = false;
                        _nextBlinkIn = 0.14;
                    }
                    else
                    {
                        _nextBlinkIn = 2.6 + _rng.NextDouble() * 2.6;
                    }
                }
            }
            else
            {
                SetFrame("idle");
                _nextBlinkIn -= dt;
                if (_nextBlinkIn <= 0)
                {
                    _blinkTimeLeft = 0.16;
                    // 25% 概率俏皮连眨两下
                    _pendingDoubleBlink = _rng.NextDouble() < 0.25;
                }
            }
            return;
        }

        (string f1, string f2, double fps) = _mood switch
        {
            PetMood.Happy => ("happy", _frames.ContainsKey("happy_2") ? "happy_2" : "happy", 2.8),
            PetMood.Angry => ("angry", _frames.ContainsKey("angry_2") ? "angry_2" : "angry", 4.5),
            PetMood.Work => ("work", _frames.ContainsKey("work_2") ? "work_2" : "work", 3.6),
            PetMood.Chill => ("happy", "idle", 0.9),
            PetMood.Sleep => ("sleep", _frames.ContainsKey("sleep_2") ? "sleep_2" : "sleep", 0.75),
            PetMood.Drag => (
                _frames.ContainsKey("drag") ? "drag" : "angry",
                _frames.ContainsKey("drag_2") ? "drag_2" : (_frames.ContainsKey("drag") ? "drag" : "angry"),
                3.2),
            _ => ("idle", "idle", 1.0)
        };

        if (f1 == f2)
        {
            SetFrame(f1);
            return;
        }

        _animAccum += dt;
        double frameDuration = 1.0 / Math.Max(0.2, fps);
        if (_animAccum >= frameDuration)
        {
            _animAccum -= frameDuration;
            _animStep = (_animStep + 1) % 2;
        }
        SetFrame(_animStep == 0 ? f1 : f2);
    }

    private void UpdateWindowMovement(double dt)
    {
        if (_isDragging || _deskStage != WorkDeskStage.None || _djDeckProgress > 0.05) return;

        var wa = SystemParameters.WorkArea;
        double floorTop = wa.Bottom - Height + 8;

        if (_isFalling)
        {
            _vy += 1850.0 * dt;
            Top += _vy * dt;
            Left += _vx * dt;
            _vx *= Math.Pow(0.25, dt);

            if (Top >= floorTop)
            {
                Top = floorTop;
                if (Math.Abs(_vy) > 190)
                {
                    _vy = -_vy * 0.30;
                    TriggerSquash(0.055);
                }
                else
                {
                    _vy = 0;
                    _vx = 0;
                    _isFalling = false;
                    TriggerSquash(0.035);
                    _state.LastLeft = Left;
                    _state.LastTop = Top;
                    _state.Save();
                }
            }
            ClampToWorkArea();
            return;
        }

        if (!_hasMoveTarget || _state.MoveMode == MovementMode.Locked || _mood is PetMood.Work or PetMood.Sleep or PetMood.Angry)
        {
            return;
        }

        if (_state.MoveMode == MovementMode.TaskbarPatrol)
        {
            double dx = _patrolTargetX - Left;
            double speed = 58.0;
            if (Math.Abs(dx) < 6)
            {
                _hasMoveTarget = false;
            }
            else
            {
                _facing = dx > 0 ? 1.0 : -1.0;
                Left += Math.Sign(dx) * Math.Min(Math.Abs(dx), speed * dt);
                Top += (floorTop - Top) * Math.Min(1.0, dt * 5.0);
                ClampToWorkArea();
            }
        }
        else if (_state.MoveMode == MovementMode.AntiGravityFloat)
        {
            double dx = _floatTargetX - Left;
            double dy = _floatTargetY - Top;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 6)
            {
                _hasMoveTarget = false;
                _state.LastLeft = Left;
                _state.LastTop = Top;
                _state.Save();
            }
            else
            {
                double speed = Math.Min(42.0, dist * 1.4);
                if (Math.Abs(dx) > 4) _facing = dx > 0 ? 1.0 : -1.0;
                Left += (dx / dist) * speed * dt;
                Top += (dy / dist) * speed * dt;
                ClampToWorkArea();
            }
        }
    }

    private void UpdateAmbientParticles(double dt)
    {
        // 2D 坐桌专属细腻氛围动效：右侧马克杯袅袅热咖啡白雾 + 左侧笔记本上方飘出迷你代码符号
        if (!_is3DActive && (_mood == PetMood.Work || _deskStage == WorkDeskStage.WorkingAtDesk) && _frames.ContainsKey("work_desk_1"))
        {
            _coffeeSteamCooldown -= dt;
            if (_coffeeSteamCooldown <= 0)
            {
                _coffeeSteamCooldown = 0.65 + _rng.NextDouble() * 0.28;
                SpawnCoffeeSteam();
            }

            _codeGlyphCooldown -= dt;
            if (_codeGlyphCooldown <= 0)
            {
                _codeGlyphCooldown = 1.35 + _rng.NextDouble() * 0.65;
                SpawnCodeGlyph();
            }
            return;
        }

        _ambientParticleCooldown -= dt;
        if (_ambientParticleCooldown > 0) return;

        switch (_mood)
        {
            case PetMood.Sleep:
                _ambientParticleCooldown = 1.1;
                SpawnZzz();
                break;
            case PetMood.Work:
                _ambientParticleCooldown = 0.95;
                SpawnSingleParticle("star", spreadX: PetImage.Width * 0.30, upward: true);
                break;
            case PetMood.Chill:
                _ambientParticleCooldown = 1.6;
                SpawnSingleParticle("star", spreadX: PetImage.Width * 0.34, upward: true);
                break;
            case PetMood.Angry:
                _ambientParticleCooldown = 0.25;
                SpawnSingleParticle("spark", spreadX: PetImage.Width * 0.35, upward: true);
                break;
            case PetMood.Happy:
                _ambientParticleCooldown = 0.45;
                SpawnSingleParticle("heart", spreadX: PetImage.Width * 0.28, upward: true);
                break;
            default:
                _ambientParticleCooldown = 2.4;
                SpawnSingleParticle("star", spreadX: PetImage.Width * 0.38, upward: true);
                break;
        }
    }

    private void SpawnBurst(string kind, int count)
    {
        for (int i = 0; i < count; i++)
        {
            SpawnSingleParticle(kind, spreadX: PetImage.Width * 0.32, upward: true, burst: true);
        }
    }

    private void SpawnSingleParticle(string kind, double spreadX, bool upward, bool burst = false)
    {
        double cx = Width / 2.0 + (_rng.NextDouble() * 2 - 1) * spreadX;
        double cy = Height - PetImage.Height * (0.45 + _rng.NextDouble() * 0.40);

        UIElement element;
        double maxLife;
        double vx, vy, gravity, spin, scale;

        if (kind == "heart")
        {
            var path = new Shapes.Path
            {
                Data = HeartGeometry,
                Fill = new SolidColorBrush(WpfColor.FromRgb(255, (byte)(120 + _rng.Next(60)), (byte)(190 + _rng.Next(50)))),
                Stroke = WpfBrushes.White,
                StrokeThickness = 0.6
            };
            element = path;
            maxLife = burst ? 1.15 + _rng.NextDouble() * 0.4 : 1.45;
            vx = (_rng.NextDouble() * 2 - 1) * (burst ? 78 : 24);
            vy = upward ? -(burst ? 65 + _rng.NextDouble() * 75 : 32 + _rng.NextDouble() * 20) : 0;
            gravity = -12;
            spin = (_rng.NextDouble() * 2 - 1) * 50;
            scale = 0.72 + _rng.NextDouble() * 0.55;
        }
        else if (kind == "spark")
        {
            var path = new Shapes.Path
            {
                Data = StarGeometry,
                Fill = new SolidColorBrush(WpfColor.FromRgb(255, (byte)(95 + _rng.Next(80)), (byte)(75 + _rng.Next(60))))
            };
            element = path;
            maxLife = 0.65 + _rng.NextDouble() * 0.25;
            vx = (_rng.NextDouble() * 2 - 1) * 105;
            vy = -50 - _rng.NextDouble() * 90;
            gravity = 160;
            spin = (_rng.NextDouble() * 2 - 1) * 240;
            scale = 0.55 + _rng.NextDouble() * 0.45;
        }
        else
        {
            var palette = new[]
            {
                WpfColor.FromRgb(175, 210, 255),
                WpfColor.FromRgb(210, 170, 255),
                WpfColor.FromRgb(255, 175, 235),
                WpfColor.FromRgb(255, 235, 155)
            };
            var path = new Shapes.Path
            {
                Data = StarGeometry,
                Fill = new SolidColorBrush(palette[_rng.Next(palette.Length)])
            };
            element = path;
            maxLife = burst ? 1.0 + _rng.NextDouble() * 0.4 : 1.7 + _rng.NextDouble() * 0.6;
            vx = (_rng.NextDouble() * 2 - 1) * (burst ? 92 : 16);
            vy = upward ? -(burst ? 55 + _rng.NextDouble() * 80 : 18 + _rng.NextDouble() * 16) : 0;
            gravity = burst ? 45 : -6;
            spin = (_rng.NextDouble() * 2 - 1) * 120;
            scale = 0.48 + _rng.NextDouble() * 0.55;
        }

        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(scale, scale));
        tg.Children.Add(new RotateTransform(_rng.NextDouble() * 360));
        element.RenderTransform = tg;

        Canvas.SetLeft(element, cx);
        Canvas.SetTop(element, cy);
        ParticleCanvas.Children.Add(element);

        _particles.Add(new Particle
        {
            Element = element,
            X = cx,
            Y = cy,
            Vx = vx,
            Vy = vy,
            Life = maxLife,
            MaxLife = maxLife,
            Gravity = gravity,
            Spin = spin,
            Angle = _rng.NextDouble() * 360,
            BaseScale = scale
        });
    }

    private void SpawnZzz()
    {
        double cx = Width / 2.0 + PetImage.Width * 0.22;
        double cy = Height - PetImage.Height * 0.80;

        var tb = new TextBlock
        {
            Text = _rng.Next(2) == 0 ? "Z" : "z",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(205, 190, 255)),
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
            FontWeight = FontWeights.Bold,
            FontSize = 15 + _rng.Next(6)
        };
        Canvas.SetLeft(tb, cx);
        Canvas.SetTop(tb, cy);
        ParticleCanvas.Children.Add(tb);

        _particles.Add(new Particle
        {
            Element = tb,
            X = cx,
            Y = cy,
            Vx = 18 + _rng.NextDouble() * 10,
            Vy = -30 - _rng.NextDouble() * 10,
            Life = 2.0,
            MaxLife = 2.0,
            Gravity = -2,
            Spin = 0,
            BaseScale = 1.0
        });
    }

    private void SpawnCoffeeSteam()
    {
        double sz = PetImage.Width;
        double cx = Width / 2.0 + sz * 0.19 + (_rng.NextDouble() * 2 - 1) * 4.0;
        double cy = Height - 22 - sz * 0.20;

        var puff = new Shapes.Ellipse
        {
            Width = 9 + _rng.NextDouble() * 4,
            Height = 7 + _rng.NextDouble() * 3,
            Fill = new SolidColorBrush(WpfColor.FromArgb(145, 240, 236, 255))
        };
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(0.7, 0.7));
        tg.Children.Add(new RotateTransform(0));
        puff.RenderTransform = tg;
        Canvas.SetLeft(puff, cx);
        Canvas.SetTop(puff, cy);
        ParticleCanvas.Children.Add(puff);

        _particles.Add(new Particle
        {
            Element = puff,
            X = cx,
            Y = cy,
            Vx = 2.0,
            Vy = -20.0 - _rng.NextDouble() * 8.0,
            Life = 2.1,
            MaxLife = 2.1,
            Gravity = -2.0,
            Spin = 0,
            BaseScale = 0.9,
            DriftPhase = _rng.NextDouble() * Math.PI * 2.0,
            DriftAmp = 10.0 + _rng.NextDouble() * 6.0,
            GrowOnFade = true
        });
    }

    private void SpawnCodeGlyph()
    {
        double sz = PetImage.Width;
        string[] glyphs = ["</>", "{ }", "✦", "✓", "01"];
        var palette = new[]
        {
            WpfColor.FromRgb(166, 210, 255),
            WpfColor.FromRgb(212, 184, 255),
            WpfColor.FromRgb(152, 236, 212)
        };

        double cx = Width / 2.0 - sz * 0.21 + (_rng.NextDouble() * 2 - 1) * 12.0;
        double cy = Height - 22 - sz * 0.30;

        var tb = new TextBlock
        {
            Text = glyphs[_rng.Next(glyphs.Length)],
            Foreground = new SolidColorBrush(palette[_rng.Next(palette.Length)]),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 10.5 + _rng.NextDouble() * 2.5
        };
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(0.95, 0.95));
        tg.Children.Add(new RotateTransform(0));
        tb.RenderTransform = tg;
        Canvas.SetLeft(tb, cx);
        Canvas.SetTop(tb, cy);
        ParticleCanvas.Children.Add(tb);

        _particles.Add(new Particle
        {
            Element = tb,
            X = cx,
            Y = cy,
            Vx = -6.0 + _rng.NextDouble() * 12.0,
            Vy = -26.0 - _rng.NextDouble() * 8.0,
            Life = 1.9,
            MaxLife = 1.9,
            Gravity = -2.0,
            Spin = 0,
            BaseScale = 0.95,
            DriftPhase = _rng.NextDouble() * Math.PI * 2.0,
            DriftAmp = 6.0
        });
    }

    private void UpdateParticles(double dt)
    {
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Life -= dt;
            if (p.Life <= 0)
            {
                ParticleCanvas.Children.Remove(p.Element);
                _particles.RemoveAt(i);
                continue;
            }

            p.Vy += p.Gravity * dt;
            double swayX = p.DriftAmp > 0 ? Math.Sin(_elapsed * 2.6 + p.DriftPhase) * p.DriftAmp * dt : 0;
            p.X += p.Vx * dt + swayX;
            p.Y += p.Vy * dt;
            p.Angle += p.Spin * dt;

            double t = p.Life / p.MaxLife;
            if (p.GrowOnFade)
            {
                double age = 1.0 - t;
                double fade = age < 0.25 ? age / 0.25 : (t < 0.5 ? t / 0.5 : 1.0);
                p.Element.Opacity = Math.Clamp(fade * 0.65, 0, 1);
            }
            else
            {
                p.Element.Opacity = Math.Clamp(t < 0.35 ? t / 0.35 : 1.0, 0, 1);
            }

            if (p.Element.RenderTransform is TransformGroup tg && tg.Children.Count >= 2)
            {
                double s = p.GrowOnFade
                    ? p.BaseScale * (0.65 + (1.0 - t) * 1.15)
                    : p.BaseScale * (0.45 + 0.55 * t);
                ((ScaleTransform)tg.Children[0]).ScaleX = s;
                ((ScaleTransform)tg.Children[0]).ScaleY = s;
                ((RotateTransform)tg.Children[1]).Angle = p.Angle;
            }

            Canvas.SetLeft(p.Element, p.X);
            Canvas.SetTop(p.Element, p.Y);
        }
    }

    // ==================== 鼠标交互（兼容 2D / 3D） ====================
    private void PetSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement surface) return;

        var dip = ScreenToDip(PointToScreen(e.GetPosition(this)));
        _dragStartScreen = dip;
        _lastScreenPos = dip;
        _windowStartLeft = Left;
        _windowStartTop = Top;
        _lastDragMoveTime = DateTime.UtcNow;
        _capturedSurface = surface;

        if (_is3DActive && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            _isOrbiting = true;
            _isPointerDown = false;
            _orbitStartYaw = _userYawDeg;
            _orbitStartPitch = _userPitchDeg;
            surface.CaptureMouse();
            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _isDragging = false;
        _isOrbiting = false;
        _isFalling = false;
        _hasMoveTarget = false;

        surface.CaptureMouse();
        e.Handled = true;
    }

    private void PetViewport3D_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _is3DActive && sender is UIElement surface)
        {
            var dip = ScreenToDip(PointToScreen(e.GetPosition(this)));
            _dragStartScreen = dip;
            _orbitStartYaw = _userYawDeg;
            _orbitStartPitch = _userPitchDeg;
            _isOrbiting = true;
            _capturedSurface = surface;
            surface.CaptureMouse();
            e.Handled = true;
        }
    }

    private void PetViewport3D_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isOrbiting)
        {
            _isOrbiting = false;
            _capturedSurface?.ReleaseMouseCapture();
            _capturedSurface = null;
            e.Handled = true;
        }
    }

    private void PetViewport3D_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_is3DActive) return;
        _userYawDeg = (_userYawDeg + (e.Delta > 0 ? 14.0 : -14.0)) % 360.0;
        e.Handled = true;
    }

    private void PetSurface_MouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_isOrbiting)
        {
            var dip = ScreenToDip(PointToScreen(e.GetPosition(this)));
            double dx = dip.X - _dragStartScreen.X;
            double dy = dip.Y - _dragStartScreen.Y;
            _userYawDeg = (_orbitStartYaw + dx * 0.75) % 360.0;
            _userPitchDeg = Math.Clamp(_orbitStartPitch + dy * 0.45, -25.0, 30.0);
            return;
        }

        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed) return;

        var curDip = ScreenToDip(PointToScreen(e.GetPosition(this)));
        double totalDx = curDip.X - _dragStartScreen.X;
        double totalDy = curDip.Y - _dragStartScreen.Y;

        if (!_isDragging && (Math.Abs(totalDx) > 6 || Math.Abs(totalDy) > 6))
        {
            _isDragging = true;
            _moodBeforeDrag = _mood;
            if (_deskStage != WorkDeskStage.None)
            {
                ForceResetWorkDeskImmediate();
            }
            // 将旋转支点切到后脖颈上方，还原提溜小猫后颈的真实单摆悬挂感！
            PetImage.RenderTransformOrigin = new WpfPoint(0.5, 0.13);
            Pet3DRotZTransform.CenterY = 0.88;
            _dragSwingRightDeg = 0;
            _dragSwingVel = 0;
            _dragStretch = 0.35;
            SetMood(PetMood.Drag, durationSec: null, showLine: true);
            TriggerSquash(-0.045);
        }

        if (_isDragging)
        {
            double stepDx = curDip.X - _lastScreenPos.X;
            double dt = Math.Max(0.008, (DateTime.UtcNow - _lastDragMoveTime).TotalSeconds);
            double velX = stepDx / dt;

            _vx = velX * 0.25;
            // 向左拖 (stepDx < 0) -> 下半身因惯性向右甩 (+_dragSwingVel)，反之亦然
            _dragSwingVel = Math.Clamp(_dragSwingVel + Math.Clamp(-stepDx * 4.2, -95.0, 95.0), -220.0, 220.0);

            Left = _windowStartLeft + totalDx;
            Top = _windowStartTop + totalDy;
            _lastScreenPos = curDip;
            _lastDragMoveTime = DateTime.UtcNow;
        }
    }

    private void PetSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isOrbiting)
        {
            _isOrbiting = false;
            _capturedSurface?.ReleaseMouseCapture();
            _capturedSurface = null;
            e.Handled = true;
            return;
        }

        if (!_isPointerDown) return;
        _isPointerDown = false;
        _capturedSurface?.ReleaseMouseCapture();
        _capturedSurface = null;

        if (_isDragging)
        {
            _isDragging = false;
            _targetAngle = 0;
            _dragSwingRightDeg = 0;
            _dragSwingVel = 0;
            _dragStretch = 0;
            PetImage.RenderTransformOrigin = new WpfPoint(0.5, 0.85);
            Pet3DRotZTransform.CenterY = 0.5;
            ClampToWorkArea();
            UpdateBubblePlacement();

            if (_state.MoveMode == MovementMode.TaskbarPatrol)
            {
                _vy = 0;
                _isFalling = true;
            }
            else
            {
                _state.LastLeft = Left;
                _state.LastTop = Top;
                _state.Save();
            }

            SetMood(_moodBeforeDrag == PetMood.Work ? PetMood.Work : PetMood.Idle, durationSec: null, showLine: false);
            TriggerSquash(0.045);
            SpawnBurst("star", 5);
            e.Handled = true;
            return;
        }

        // 单击 / 双击判断
        var now = DateTime.UtcNow;
        if ((now - _lastLeftClickUp).TotalMilliseconds < 320)
        {
            _lastLeftClickUp = DateTime.MinValue;
            OnPetDoubleClick();
            e.Handled = true;
            return;
        }
        _lastLeftClickUp = now;

        OnPetSingleClick();
        e.Handled = true;
    }

    private void OnPetSingleClick()
    {
        var now = DateTime.UtcNow;
        _recentPokeTimes.Enqueue(now);
        while (_recentPokeTimes.Count > 0 && (now - _recentPokeTimes.Peek()).TotalSeconds > 5.0)
        {
            _recentPokeTimes.Dequeue();
        }

        TriggerSquash(0.05);

        if (_recentPokeTimes.Count >= 4)
        {
            // 连续狂戳 -> 傲娇炸毛哈气
            HideMonitorCard();
            SetMood(PetMood.Angry, durationSec: 4.5, showLine: true);
            SpawnBurst("spark", 9);
            _recentPokeTimes.Clear();
        }
        else
        {
            // 单击直接弹出「反重力实时监控」HUD 卡片 + 轻快小动画 Feedback！
            if (_deskStage == WorkDeskStage.None)
            {
                SetMood(PetMood.Happy, durationSec: 3.0, showLine: false);
                if (_is3DActive)
                {
                    _spinBurstDeg += 360.0;
                    _jumpVel = 0.48;
                }
            }
            SpawnBurst("star", 4);
            AddAffinity(1);
            _ = ShowMonitorCardAsync(forceOpen: true);
        }
    }

    private void OnPetDoubleClick()
    {
        TriggerSquash(0.055);
        if (_mood == PetMood.Work || _deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk)
        {
            _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(3);
            ExitWorkDeskSequence(PetMood.Idle, "搬砖暂告一段落！收起电脑出来歇口气~");
        }
        else
        {
            _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(10);
            EnterWorkDeskSequence();
            SpawnBurst("star", 8);
        }
    }

    private WpfPoint ScreenToDip(WpfPoint screenPx)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            return source.CompositionTarget.TransformFromDevice.Transform(screenPx);
        }
        return screenPx;
    }

    // ==================== 自主行为与贴心提醒 ====================
    private void AiTimer_Tick(object? sender, EventArgs e)
    {
        _aiTimer.Interval = TimeSpan.FromSeconds(18 + _rng.Next(20));
        if (_isDragging || _isFalling || !IsVisible) return;

        if (_mood == PetMood.Work)
        {
            if (_rng.NextDouble() < 0.35)
            {
                ShowBubble(PetDialogues.Pick(PetDialogues.WorkLines), 5.0);
            }
            return;
        }

        if (_mood == PetMood.Sleep)
        {
            if (_rng.NextDouble() < 0.25)
            {
                ShowBubble(PetDialogues.Pick(PetDialogues.SleepLines), 5.0);
            }
            return;
        }

        if (_mood != PetMood.Idle) return;

        // 音乐播放 / 打碟期间禁止随机哄睡或扛着 DJ 台乱飘！
        if (_state.MusicLinkEnabled && IsEffectiveMusicPlaying())
        {
            if (_isDjDeckActive || _djDeckProgress > 0.05)
            {
                _hasMoveTarget = false;
            }
            if (_rng.NextDouble() < 0.18 && MonitorCard.Visibility != Visibility.Visible)
            {
                ShowBubble(PetDialogues.Pick(_isMusicHypeVisual
                    ? PetDialogues.MusicDjDropLines
                    : PetDialogues.MusicTrackSwitchChillLines), 4.6);
            }
            return;
        }

        double roll = _rng.NextDouble();
        var wa = SystemParameters.WorkArea;
        if (roll < 0.36 && _state.MoveMode != MovementMode.Locked)
        {
            // 随机轻盈漫步或悬浮漂移
            double pad = 40;
            if (_state.MoveMode == MovementMode.TaskbarPatrol)
            {
                _patrolTargetX = wa.Left + pad + _rng.NextDouble() * Math.Max(40, wa.Width - Width - pad);
                _hasMoveTarget = true;
            }
            else
            {
                _floatTargetX = wa.Left + pad + _rng.NextDouble() * Math.Max(40, wa.Width - Width - pad);
                _floatTargetY = wa.Top + 60 + _rng.NextDouble() * Math.Max(40, wa.Height - Height - 80);
                _hasMoveTarget = true;
            }
        }
        else if (roll < 0.50)
        {
            // 偶尔打盹
            SetMood(PetMood.Sleep, durationSec: 22.0, showLine: true);
        }
        else if (roll < 0.85)
        {
            // 随机冒泡
            ShowBubble(PetDialogues.Pick(PetDialogues.IdleLines), 5.5);
        }
    }

    private void StartOrCancelPomodoro()
    {
        if (_pomodoroActive)
        {
            _pomodoroActive = false;
            _pomodoroTimer.Stop();
            ShowBubble("好哒，番茄钟已取消，随时听候差遣~", 3.5, force: true);
            return;
        }

        _pomodoroActive = true;
        _pomodoroEndAt = DateTime.UtcNow.AddMinutes(25);
        _pomodoroTimer.Start();
        EnterWorkDeskSequence(PetDialogues.Pick(PetDialogues.PomodoroStartLines));
        SpawnBurst("star", 8);
    }

    private void PomodoroTimer_Tick(object? sender, EventArgs e)
    {
        if (!_pomodoroActive) return;
        if (DateTime.UtcNow >= _pomodoroEndAt)
        {
            _pomodoroActive = false;
            _pomodoroTimer.Stop();
            ExitWorkDeskSequence(PetMood.Happy, PetDialogues.Pick(PetDialogues.PomodoroDoneLines));
            ShowBubble(PetDialogues.Pick(PetDialogues.PomodoroDoneLines), 8.0, force: true);
            SpawnBurst("star", 12);
            SpawnBurst("heart", 6);
            AddAffinity(8);
        }
    }

    private void DrinkTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        ShowBubble(PetDialogues.Pick(PetDialogues.DrinkReminderLines), 7.5, force: true);
        SpawnBurst("star", 6);
    }

    private async System.Threading.Tasks.Task CheckAntigravityReplyAsync()
    {
        if (_isReplyChecking || _isDragging) return;
        _isReplyChecking = true;
        try
        {
            var snap = await System.Threading.Tasks.Task.Run(() => _agMonitor.ReadLatest(_state));
            if (!_replyWatcherInitialized)
            {
                // 启动首次采样仅记录基线签名，避免误弹历史旧消息
                _lastSeenReplySignature = snap.FinalReplySignature;
                _replyWatcherInitialized = true;
                return;
            }

            if (snap.HasData
                && !string.IsNullOrEmpty(snap.FinalReplySignature)
                && snap.FinalReplySignature != _lastSeenReplySignature)
            {
                _lastSeenReplySignature = snap.FinalReplySignature;
                _lastUsageSnap = snap;

                if (_state.AutoShowMonitorOnReply
                    && IsVisible
                    && MonCalibratePanel.Visibility != Visibility.Visible)
                {
                    RenderMonitorCard(snap);
                    HideBubble();
                    MonitorCard.Visibility = Visibility.Visible;
                    var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    };
                    MonitorCard.BeginAnimation(OpacityProperty, fadeIn);
                    _monitorHideTimer.Stop();
                    _monitorHideTimer.Interval = TimeSpan.FromSeconds(8.5);
                    _monitorHideTimer.Start();
                    SpawnBurst("star", 4);
                }
            }
        }
        finally
        {
            _isReplyChecking = false;
        }
    }

    private void WorkPollTimer_Tick(object? sender, EventArgs e)
    {
        _ = CheckAntigravityReplyAsync();
        _lastWorkSnap = _workMonitor.Poll();
        if (!_state.AutoFollowWorkState || !IsVisible || _isDragging || _isFalling) return;
        if (DateTime.UtcNow < _manualMoodLockUntil) return;
        if (_mood is PetMood.Angry or PetMood.Drag) return;
        if (_pomodoroActive) return; // 番茄钟期间保持专注
        if (_musicDemoEnabled) return; // 音乐演示试玩期间不被工作状态打断

        var cur = _lastWorkSnap.Kind;
        var prev = _prevActivityKind;
        _prevActivityKind = cur;

        if (prev == WorkActivityKind.Away && cur != WorkActivityKind.Away)
        {
            SetMood(PetMood.Happy, 3.2, false, PetDialogues.Pick(PetDialogues.WelcomeBackLines));
            SpawnBurst("star", 6);
            return;
        }

        if (cur == WorkActivityKind.Away)
        {
            // 正在放歌 / 打碟时保持清醒陪听，不因键鼠闲置按头休眠！
            if (_state.MusicLinkEnabled && IsEffectiveMusicPlaying())
            {
                return;
            }
            _codingConsecutivePolls = 0;
            _nonCodingConsecutivePolls = 0;
            if (_deskStage != WorkDeskStage.None)
            {
                ExitWorkDeskSequence(PetMood.Sleep, PetDialogues.Pick(PetDialogues.AwaySleepLines));
            }
            else if (_mood != PetMood.Sleep)
            {
                SetMood(PetMood.Sleep, null, false, PetDialogues.Pick(PetDialogues.AwaySleepLines));
            }
            return;
        }

        if (cur == WorkActivityKind.Coding)
        {
            _codingConsecutivePolls++;
            _nonCodingConsecutivePolls = 0;
            if (_codingConsecutivePolls >= 2) // 防抖 4 秒确认真的在干活，再走去电脑前坐下！
            {
                if (_deskStage == WorkDeskStage.None && _mood != PetMood.Work)
                {
                    EnterWorkDeskSequence(PetDialogues.Pick(PetDialogues.CodingEnterLines));
                    _lastEncourageAt = DateTime.UtcNow;
                    _lastDrinkSuggestAt = DateTime.UtcNow;
                }
                else if (_deskStage == WorkDeskStage.WorkingAtDesk && _lastWorkSnap.ContinuousCodingMinutes >= 45 && (DateTime.UtcNow - _lastDrinkSuggestAt).TotalMinutes >= 45)
                {
                    _lastDrinkSuggestAt = DateTime.UtcNow;
                    ShowBubble($"老板已连续搬砖 {_lastWorkSnap.ContinuousCodingMinutes} 分钟啦！起身喝口水、远眺 20 秒吧~", 7.5, force: true);
                    SpawnBurst("heart", 6);
                }
                else if (_deskStage == WorkDeskStage.WorkingAtDesk && (DateTime.UtcNow - _lastEncourageAt).TotalMinutes >= 15)
                {
                    _lastEncourageAt = DateTime.UtcNow;
                    ShowBubble(PetDialogues.Pick(PetDialogues.CodingEncourageLines), 5.0);
                }
            }
            return;
        }

        // 非 Coding 状态防抖计数
        _codingConsecutivePolls = 0;
        _nonCodingConsecutivePolls++;

        if (cur == WorkActivityKind.Chilling)
        {
            bool speak = (DateTime.UtcNow - _lastChillCommentAt).TotalMinutes >= 3;
            if (_deskStage != WorkDeskStage.None && _nonCodingConsecutivePolls >= 3)
            {
                ExitWorkDeskSequence(PetMood.Chill, speak ? PetDialogues.Pick(PetDialogues.ChillCaughtLines) : null);
                if (speak) _lastChillCommentAt = DateTime.UtcNow;
            }
            else if (_deskStage == WorkDeskStage.None && _mood != PetMood.Chill)
            {
                SetMood(PetMood.Chill, null, false, speak ? PetDialogues.Pick(PetDialogues.ChillCaughtLines) : null);
                if (speak) _lastChillCommentAt = DateTime.UtcNow;
            }
            return;
        }

        // Normal：连续离开办公窗口 6 秒后，从电脑前起身走出来！
        if (_deskStage != WorkDeskStage.None && _nonCodingConsecutivePolls >= 3)
        {
            ExitWorkDeskSequence(PetMood.Idle, "老板切出去忙别的事啦，我起身出来溜达会儿~");
        }
        else if (prev != WorkActivityKind.Normal && _deskStage == WorkDeskStage.None && _mood is PetMood.Work or PetMood.Chill or PetMood.Sleep)
        {
            SetMood(PetMood.Idle, null, false);
        }
    }

    // ==================== 右键菜单与系统托盘 ====================
    private void PetSurface_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        _wpfMenu = BuildWpfContextMenu();
        _wpfMenu.IsOpen = true;
        e.Handled = true;
    }

    private System.Windows.Controls.ContextMenu BuildWpfContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();

        var header = new MenuItem
        {
            Header = $"✨ {_state.GetLevelTitle()}（{_state.Affinity}/{_state.GetNextLevelThreshold()}）",
            IsEnabled = false
        };
        menu.Items.Add(header);
        menu.Items.Add(new MenuItem
        {
            Header = _lastWorkSnap.StatusSummary,
            IsEnabled = false
        });
        menu.Items.Add(new Separator());

        AddItem(menu, "📊 反重力实时监控", () => _ = ShowMonitorCardAsync(forceOpen: true));
        AddItem(menu, "🔔 每次回复完成自动弹出监控", () =>
        {
            _state.AutoShowMonitorOnReply = !_state.AutoShowMonitorOnReply;
            _state.Save();
            ShowBubble(_state.AutoShowMonitorOnReply
                ? "已开启！以后每次对话输出完结果我就自动亮出 HUD 给你看~"
                : "已关闭自动弹出监控，想看的时候点我一下就行啦。", 4.2, force: true);
        }, _state.AutoShowMonitorOnReply);
        AddItem(menu, "🧠 自动跟进电脑工作状态", () =>
        {
            _state.AutoFollowWorkState = !_state.AutoFollowWorkState;
            _manualMoodLockUntil = DateTime.MinValue;
            _state.Save();
            ShowBubble(_state.AutoFollowWorkState
                ? "已开启工作状态跟进！你写代码我就敲键盘，摸鱼我就围观~"
                : "已关闭自动跟进，现在完全听你手动切状态啦。", 4.5, force: true);
        }, _state.AutoFollowWorkState);

        // 3D 音乐律动与歌词子菜单
        var musicMenu = new MenuItem { Header = "🎵 音乐律动与歌词" };
        AddItem(musicMenu, "启用听歌自动律动与 3D 道具", () =>
        {
            _state.MusicLinkEnabled = !_state.MusicLinkEnabled;
            _state.Save();
            _beatAnalyzer.SetActive(_state.MusicLinkEnabled && IsEffectiveMusicPlaying());
            UpdateMusicCapsuleVisibility();
            ShowBubble(_state.MusicLinkEnabled
                ? "🎵 听歌律动开启！放首燃曲看看我的 DJ 打碟台~"
                : "已关闭音乐道具联动。", 4.2, force: true);
        }, _state.MusicLinkEnabled);
        AddItem(musicMenu, "显示底部曲目与实时歌词胶囊", () =>
        {
            _state.ShowMusicCapsule = !_state.ShowMusicCapsule;
            _state.Save();
            UpdateMusicCapsuleVisibility();
        }, _state.ShowMusicCapsule);
        AddItem(musicMenu, "🎤 显示独立大字桌面歌词", () =>
        {
            ToggleDesktopLyrics();
        }, _state.ShowDesktopLyrics);
        AddItem(musicMenu, "🔒 锁定桌面歌词（鼠标点击穿透）", () =>
        {
            bool next = !_state.DesktopLyricsClickThrough;
            _lyricsOverlay?.SetClickThrough(next);
            ShowBubble(next ? "🔒 桌面歌词已锁定并开启点击穿透（右键或托盘可解锁）" : "🔓 桌面歌词已解锁，悬停可拖拽和调字号~", 4.0, force: true);
        }, _state.DesktopLyricsClickThrough);
        var lyricsSizeMenu = new MenuItem { Header = "🔠 桌面歌词字号" };
        foreach (double fs in new[] { 22.0, 28.0, 34.0, 40.0 })
        {
            double cap = fs;
            string lbl = fs switch { 22 => "紧凑 (22px)", 28 => "标准 (28px)", 34 => "超大 (34px)", _ => "巨幕 (40px)" };
            AddItem(lyricsSizeMenu, lbl, () =>
            {
                _lyricsOverlay?.ApplyFontSize(cap);
                ShowBubble($"已将桌面歌词字号调整为 {(int)cap}px~", 2.8, force: true);
            }, Math.Abs(_state.DesktopLyricsFontSize - fs) < 1.0);
        }
        musicMenu.Items.Add(lyricsSizeMenu);
        var lyricsTransMenu = new MenuItem { Header = "🌐 歌词翻译与副行显示" };
        (LyricTranslationMode Mode, string Label)[] transItems =
        [
            (LyricTranslationMode.Translation, "译文优先（无译文显示下一句）"),
            (LyricTranslationMode.Romanization, "罗马音 / 音译优先"),
            (LyricTranslationMode.TranslationAndRoman, "罗马音 + 译文双显"),
            (LyricTranslationMode.NextLineOnly, "仅下一句预告（关闭翻译）"),
            (LyricTranslationMode.OriginalOnly, "纯净单行原文（隐藏副行）")
        ];
        foreach (var (tm, tl) in transItems)
        {
            var capturedMode = tm;
            AddItem(lyricsTransMenu, tl, () => SetLyricTranslationMode(capturedMode), _state.LyricTranslationMode == tm);
        }
        musicMenu.Items.Add(lyricsTransMenu);
        AddItem(musicMenu, "🎯 重置桌面歌词到底部居中", () =>
        {
            _lyricsOverlay?.CenterBottom(save: true);
            ShowBubble("桌面歌词已回到屏幕底部居中啦~", 2.8, force: true);
        });
        AddItem(musicMenu, "气泡偶尔哼唱当前歌词", () =>
        {
            _state.MusicLyricBubblesEnabled = !_state.MusicLyricBubblesEnabled;
            _state.Save();
        }, _state.MusicLyricBubblesEnabled);
        musicMenu.Items.Add(new Separator());
        AddItem(musicMenu, "✨ Vibe：自动感知（慢歌耳机 / 燃曲DJ）", () => SetMusicVibe(MusicVibePreference.Auto), _state.MusicVibeMode == MusicVibePreference.Auto);
        AddItem(musicMenu, "🎧 Vibe：锁定发光星空耳机", () => SetMusicVibe(MusicVibePreference.ChillHeadphones), _state.MusicVibeMode == MusicVibePreference.ChillHeadphones);
        AddItem(musicMenu, "🎛 Vibe：锁定赛博墨镜 + DJ 打碟台", () => SetMusicVibe(MusicVibePreference.HypeDj), _state.MusicVibeMode == MusicVibePreference.HypeDj);
        musicMenu.Items.Add(new Separator());
        AddItem(musicMenu, "🎉 试玩演示：赛博 DJ 蹦迪 (128 BPM)", () => ToggleMusicDemo(true), _musicDemoEnabled && _musicDemoHype);
        AddItem(musicMenu, "🎧 试玩演示：慢歌星空耳机", () => ToggleMusicDemo(false), _musicDemoEnabled && !_musicDemoHype);
        if (_musicDemoEnabled)
        {
            AddItem(musicMenu, "⏹ 停止演示模式", StopMusicDemo);
        }
        menu.Items.Add(musicMenu);

        // 3D / 2D 形态切换
        var viewMenu = new MenuItem { Header = "🧊 3D / 2D 形态" };
        var item3D = new MenuItem
        {
            Header = _has3DModel ? "🧊 3D 实体手办形态" : "🧊 3D 实体手办形态（未找到模型）",
            IsChecked = _is3DActive,
            IsEnabled = _has3DModel
        };
        item3D.Click += (_, _) =>
        {
            _state.Use3DMode = true;
            ApplyDisplayMode();
            ShowBubble("叮！切换为 3D 实体形态！滚轮或 Shift+左键拖动可以 360° 看我哦~", 4.5);
            SpawnBurst("star", 8);
        };
        viewMenu.Items.Add(item3D);
        AddItem(viewMenu, "🎨 2D 清透精绘形态（10 帧含坐桌）", () =>
        {
            _state.Use3DMode = false;
            ApplyDisplayMode();
            ShowBubble("切换回 2D 清透立绘形态啦~", 3.5);
        }, !_is3DActive);
        viewMenu.Items.Add(new Separator());
        AddItem(viewMenu, "👀 3D 视线跟随鼠标", () =>
        {
            _state.FollowMouse3D = !_state.FollowMouse3D;
            _state.Save();
        }, _state.FollowMouse3D);
        AddItem(viewMenu, "🔄 3D 自动慢速展示转圈", () =>
        {
            _state.AutoSpin3D = !_state.AutoSpin3D;
            _state.Save();
        }, _state.AutoSpin3D);
        AddItem(viewMenu, "↩ 重置 3D 正面视角", () =>
        {
            _userYawDeg = 0;
            _userPitchDeg = 0;
            _spinBurstDeg = 0;
        });
        menu.Items.Add(viewMenu);

        // 3D 表情预览（仅在有骨骼表情包时可用）
        if (_rigPlayer != null)
        {
            var exprMenu = new MenuItem { Header = "😊 3D 表情预览" };
            (string key, string label)[] exprItems =
            [
                ("auto", "自动跟随动作"),
                ("neutral", "原版清亮异瞳"),
                ("blink", "温柔闭眼眨眼"),
                ("happy", "开心笑眼"),
                ("angry", "傲娇斜眼"),
                ("work", "专注盯屏"),
                ("sleep", "熟睡安详"),
                ("drag", "委屈呆萌"),
                ("chill", "摸鱼单眼 Wink")
            ];
            foreach (var (ek, el) in exprItems)
            {
                string captured = ek;
                AddItem(exprMenu, el, () =>
                {
                    _state.ManualExpression = captured;
                    _state.Save();
                }, string.Equals(_state.ManualExpression, ek, StringComparison.OrdinalIgnoreCase));
            }
            menu.Items.Add(exprMenu);
        }

        // 状态切换
        var moodMenu = new MenuItem { Header = "🎭 切换状态" };
        AddItem(moodMenu, "待机悬浮", () => { _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(5); ExitWorkDeskSequence(PetMood.Idle, "收起电脑出来待机啦~"); }, _mood == PetMood.Idle && _deskStage == WorkDeskStage.None);
        AddItem(moodMenu, "开心撒娇", () => { _manualMoodLockUntil = DateTime.UtcNow.AddSeconds(10); ForceResetWorkDeskImmediate(); SetMood(PetMood.Happy, 8, true); SpawnBurst("heart", 8); }, _mood == PetMood.Happy);
        AddItem(moodMenu, "💻 去电脑前坐下打字", () => { _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(10); EnterWorkDeskSequence(); }, _deskStage is WorkDeskStage.WalkingToDesk or WorkDeskStage.SittingDown or WorkDeskStage.WorkingAtDesk);
        AddItem(moodMenu, "😏 摸鱼围观", () => { _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(10); ExitWorkDeskSequence(PetMood.Chill, PetDialogues.Pick(PetDialogues.ChillCaughtLines)); }, _mood == PetMood.Chill);
        AddItem(moodMenu, "摸鱼打盹", () => { _manualMoodLockUntil = DateTime.UtcNow.AddMinutes(10); ExitWorkDeskSequence(PetMood.Sleep, PetDialogues.Pick(PetDialogues.SleepLines)); }, _mood == PetMood.Sleep);
        AddItem(moodMenu, "傲娇哈气", () => { _manualMoodLockUntil = DateTime.UtcNow.AddSeconds(6); ForceResetWorkDeskImmediate(); SetMood(PetMood.Angry, 5, true); SpawnBurst("spark", 8); }, _mood == PetMood.Angry);
        menu.Items.Add(moodMenu);

        // 投喂互动
        var feedMenu = new MenuItem { Header = "🐟 投喂互动" };
        AddItem(feedMenu, "投喂小鱼干 (+10)", () =>
        {
            SetMood(PetMood.Happy, 5.0, false, PetDialogues.Pick(PetDialogues.FeedFishLines));
            SpawnBurst("heart", 9);
            TriggerSquash(0.055);
            AddAffinity(10);
        });
        AddItem(feedMenu, "投喂 15% 算力电池 (+15)", () =>
        {
            SetMood(PetMood.Happy, 6.0, false, PetDialogues.Pick(PetDialogues.FeedQuotaBatteryLines));
            SpawnBurst("star", 14);
            SpawnBurst("heart", 6);
            TriggerSquash(0.06);
            AddAffinity(15);
        });
        menu.Items.Add(feedMenu);

        // 运动模式
        var moveMenu = new MenuItem { Header = "🪐 运动模式" };
        AddItem(moveMenu, "反重力自由漂浮", () => SetMoveMode(MovementMode.AntiGravityFloat), _state.MoveMode == MovementMode.AntiGravityFloat);
        AddItem(moveMenu, "任务栏底边巡逻", () => SetMoveMode(MovementMode.TaskbarPatrol), _state.MoveMode == MovementMode.TaskbarPatrol);
        AddItem(moveMenu, "锁定当前位置", () => SetMoveMode(MovementMode.Locked), _state.MoveMode == MovementMode.Locked);
        menu.Items.Add(moveMenu);

        // 外观尺寸
        var sizeMenu = new MenuItem { Header = "📏 外观尺寸" };
        AddItem(sizeMenu, "小巧 (160px)", () => ApplyPetSize(160), _state.PetSize == 160);
        AddItem(sizeMenu, "标准 (220px)", () => ApplyPetSize(220), _state.PetSize == 220);
        AddItem(sizeMenu, "大号 (280px)", () => ApplyPetSize(280), _state.PetSize == 280);
        AddItem(sizeMenu, "大手办 (340px)", () => ApplyPetSize(340), _state.PetSize == 340);
        menu.Items.Add(sizeMenu);

        // 贴心工具
        var toolMenu = new MenuItem { Header = "⏱ 贴心工具" };
        string pomoLabel = _pomodoroActive
            ? $"取消番茄钟（剩 {Math.Max(1, (int)Math.Ceiling((_pomodoroEndAt - DateTime.UtcNow).TotalMinutes))} 分钟）"
            : "开启 25 分钟番茄钟";
        AddItem(toolMenu, pomoLabel, StartOrCancelPomodoro, _pomodoroActive);
        AddItem(toolMenu, "45 分钟喝水提醒", ToggleDrinkReminder, _state.DrinkReminderEnabled);
        AddItem(toolMenu, "免打扰（静音气泡）", () =>
        {
            _state.MuteBubbles = !_state.MuteBubbles;
            _state.Save();
            if (_state.MuteBubbles) HideBubble();
        }, _state.MuteBubbles);
        menu.Items.Add(toolMenu);

        menu.Items.Add(new Separator());
        AddItem(menu, "窗口始终置顶", () =>
        {
            _state.Topmost = !_state.Topmost;
            Topmost = _state.Topmost;
            _state.Save();
        }, _state.Topmost);
        AddItem(menu, "🚀 开机自动启动", ToggleAutoStart, IsAutoStartEnabled());
        AddItem(menu, "📌 创建桌面快捷方式", () => CreateDesktopShortcut());
        AddItem(menu, "回到右下角", ResetToBottomRight);
        AddItem(menu, "隐藏到托盘", () => Hide());
        menu.Items.Add(new Separator());
        AddItem(menu, "退出反重力哈基米", ExitApp);

        return menu;
    }

    private static void AddItem(ItemsControl parent, string header, Action onClick, bool isChecked = false)
    {
        var item = new MenuItem { Header = header, IsChecked = isChecked };
        item.Click += (_, _) => onClick();
        parent.Items.Add(item);
    }

    private void SetMoveMode(MovementMode mode)
    {
        _state.MoveMode = mode;
        _hasMoveTarget = false;
        _state.Save();

        if (mode == MovementMode.TaskbarPatrol)
        {
            _vy = 0;
            _isFalling = true;
            ShowBubble("切换为「任务栏底边巡逻」模式，咚~", 3.5);
        }
        else if (mode == MovementMode.AntiGravityFloat)
        {
            _isFalling = false;
            ShowBubble("反重力引擎重启！自由漂浮~", 3.5);
        }
        else
        {
            _isFalling = false;
            ShowBubble("好哒，我乖乖站在这儿不动~", 3.5);
        }
    }

    private const string AutoStartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "HakimiDesktopPet";

    private static string CurrentExePath =>
        Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HakimiPet.exe");

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, false);
            var val = key?.GetValue(AutoStartValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private void ToggleAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, true)
                ?? Registry.CurrentUser.CreateSubKey(AutoStartRunKey, true);
            if (IsAutoStartEnabled())
            {
                key.DeleteValue(AutoStartValueName, false);
                ShowBubble("已关闭开机自动启动~", 3.5, force: true);
            }
            else
            {
                key.SetValue(AutoStartValueName, $"\"{CurrentExePath}\"");
                ShowBubble("已开启开机自动启动！以后开机我就自己跑出来找老板~", 4.5, force: true);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("ToggleAutoStart", ex);
            ShowBubble("开机自启设置失败啦，详见 crash.log", 4.0, force: true);
        }
    }

    private void CreateDesktopShortcut(bool showToast = true)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "反重力哈基米.lnk");
            string exePath = CurrentExePath;
            string workDir = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "app.ico");

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                throw new InvalidOperationException("WScript.Shell COM 不可用");
            }
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = exePath;
            shortcut.WorkingDirectory = workDir;
            shortcut.Description = "反重力哈基米桌面宠物";
            if (File.Exists(icoPath))
            {
                shortcut.IconLocation = icoPath;
            }
            shortcut.Save();

            if (showToast)
            {
                ShowBubble("已把「反重力哈基米」快捷方式放到桌面啦！双击即可独立常驻~", 4.5, force: true);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("CreateDesktopShortcut", ex);
            if (showToast)
            {
                ShowBubble("创建桌面快捷方式失败啦，详见 crash.log", 4.0, force: true);
            }
        }
    }

    private void ToggleDrinkReminder()
    {
        _state.DrinkReminderEnabled = !_state.DrinkReminderEnabled;
        _state.Save();
        if (_state.DrinkReminderEnabled)
        {
            _drinkTimer.Start();
            ShowBubble("喝水提醒已开启，每 45 分钟催老板补水！", 4.0, force: true);
        }
        else
        {
            _drinkTimer.Stop();
            ShowBubble("喝水提醒已关闭，老板自己也要记得喝水呀。", 4.0, force: true);
        }
    }

    private void InitTrayIcon()
    {
        string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
        {
            _trayIconHandle = new Drawing.Icon(icoPath);
        }

        var trayMenu = new WinForms.ContextMenuStrip();
        trayMenu.Items.Add("呼出哈基米 / 回到右下角", null, (_, _) => Dispatcher.Invoke(ResetToBottomRight));
        trayMenu.Items.Add("反重力实时监控", null, (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            _ = ShowMonitorCardAsync(forceOpen: true);
        }));
        trayMenu.Items.Add("隐藏桌宠", null, (_, _) => Dispatcher.Invoke(Hide));
        trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        trayMenu.Items.Add("投喂小鱼干 (+10)", null, (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            SetMood(PetMood.Happy, 5.0, false, PetDialogues.Pick(PetDialogues.FeedFishLines));
            SpawnBurst("heart", 9);
            AddAffinity(10);
        }));
        trayMenu.Items.Add("专注搬砖模式", null, (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            SetMood(PetMood.Work, null, true);
        }));
        trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        trayMenu.Items.Add("显示 / 隐藏桌面歌词", null, (_, _) => Dispatcher.Invoke(ToggleDesktopLyrics));
        trayMenu.Items.Add("锁定 / 解锁桌面歌词穿透", null, (_, _) => Dispatcher.Invoke(() =>
        {
            bool next = !_state.DesktopLyricsClickThrough;
            _lyricsOverlay?.SetClickThrough(next);
            ShowBubble(next ? "🔒 桌面歌词已锁定穿透" : "🔓 桌面歌词已解锁", 3.2, force: true);
        }));
        trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        var autoStartTrayItem = new WinForms.ToolStripMenuItem("开机自动启动")
        {
            Checked = IsAutoStartEnabled()
        };
        autoStartTrayItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            ToggleAutoStart();
            autoStartTrayItem.Checked = IsAutoStartEnabled();
        });
        trayMenu.Items.Add(autoStartTrayItem);
        trayMenu.Items.Add("创建桌面快捷方式", null, (_, _) => Dispatcher.Invoke(() => CreateDesktopShortcut()));
        trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApp));

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = "反重力哈基米桌宠",
            Icon = _trayIconHandle ?? Drawing.SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ResetToBottomRight);
    }

    private void ExitApp()
    {
        _state.LastLeft = Left;
        _state.LastTop = Top;
        _state.Save();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _musicClosing = true;
        CompositionTarget.Rendering -= OnRenderFrame;
        _aiTimer.Stop();
        _bubbleHideTimer.Stop();
        _monitorHideTimer.Stop();
        _pomodoroTimer.Stop();
        _drinkTimer.Stop();
        _workPollTimer.Stop();

        try { _lyricsCts?.Cancel(); } catch { }
        try { _lyricsCts?.Dispose(); } catch { }
        _musicMonitor.Dispose();
        _beatAnalyzer.Dispose();
        _lyricCalibrator.Dispose();
        _lyricsService.Dispose();
        if (_lyricsOverlay != null)
        {
            try { _lyricsOverlay.Close(); } catch { }
            _lyricsOverlay = null;
        }

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _trayIconHandle?.Dispose();
        _trayIconHandle = null;

        base.OnClosed(e);
        WpfApp.Current.Shutdown();
    }

    // ==================== 音乐律动、3D 道具与实时歌词联动 ====================
    private void InitMusicSubsystem()
    {
        _lyricsOverlay = new LyricsOverlayWindow(_state);
        _lyricsOverlay.PrevClicked += async () =>
        {
            if (!_musicDemoEnabled) await _musicMonitor.PreviousTrackAsync();
        };
        _lyricsOverlay.PlayPauseClicked += async () =>
        {
            if (_musicDemoEnabled) StopMusicDemo();
            else await _musicMonitor.TogglePlayPauseAsync();
        };
        _lyricsOverlay.NextClicked += async () =>
        {
            if (!_musicDemoEnabled) await _musicMonitor.NextTrackAsync();
            else ToggleMusicDemo(!_musicDemoHype);
        };
        _lyricsOverlay.LockToggled += locked =>
        {
            ShowBubble(locked ? "🔒 桌面歌词已开启鼠标穿透（右键桌宠或托盘可解锁）" : "🔓 桌面歌词已解锁~", 3.8, force: true);
        };
        _lyricsOverlay.CloseRequested += () =>
        {
            _state.ShowDesktopLyrics = false;
            _state.Save();
            UpdateMusicCapsuleVisibility();
            ShowBubble("已隐藏独立大字桌面歌词，点击胶囊「词」或右键菜单可随时找回~", 3.8, force: true);
        };
        _lyricsOverlay.OffsetAdjusted += deltaMs => AdjustCurrentLyricOffset(deltaMs, reset: false);
        _lyricsOverlay.OffsetResetRequested += () => AdjustCurrentLyricOffset(0, reset: true);
        _lyricsOverlay.AutoCalibrateRequested += () =>
        {
            if (!_musicDemoEnabled && _lastMusicSnap.HasSession && _currentLyrics is { Lines.Count: >= 4 })
            {
                _lyricCalibrator.UpdatePlaybackState(_lastMusicSnap, _state.GlobalLyricOffsetMs);
                _lyricCalibrator.StartForTrack(_lastMusicSnap.SongKey, _currentLyrics, manualTrigger: true, existingOffsetMs: 0);
                ShowBubble("⚡ 正在本地监听人声包络，自动对齐当前歌曲残差延迟（约 14~22s）…", 4.0, force: true);
            }
            else
            {
                ShowBubble("请先播放一首带歌词的歌再点自动校准哦~", 3.2, force: true);
            }
        };
        _lyricsOverlay.TranslationModeChanged += SetLyricTranslationMode;
        RefreshOffsetBadge();
        _lyricsOverlay.UpdateTranslationModeBadge(_state.LyricTranslationMode);

        _lyricCalibrator.StatusChanged += status =>
        {
            if (_musicClosing) return;
            Dispatcher.BeginInvoke(() =>
            {
                _calibratorStatusText = status;
                UpdateLyricsSourceStatusUi();
            });
        };
        _lyricCalibrator.OffsetCalibrated += (songKey, appliedMs, conf, epMs) =>
        {
            if (_musicClosing) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (appliedMs == 0) _state.LyricOffsetsMs.Remove(songKey);
                else _state.LyricOffsetsMs[songKey] = appliedMs;
                _state.Save();
                if (_lastMusicSnap.SongKey == songKey)
                {
                    RefreshOffsetBadge();
                    PushDesktopLyricsOverlay();
                    RefreshMusicCapsuleText();
                }
            });
        };

        _musicMonitor.SnapshotUpdated += snap =>
        {
            if (_musicClosing) return;
            Dispatcher.BeginInvoke(() => OnMusicSnapshotUpdated(snap));
        };
        _musicMonitor.TrackChanged += snap =>
        {
            if (_musicClosing) return;
            Dispatcher.BeginInvoke(() => OnMusicTrackChanged(snap));
        };
        _ = _musicMonitor.StartAsync();
        UpdateMusicCapsuleVisibility();
    }

    private bool IsEffectiveMusicPlaying() =>
        _musicDemoEnabled || (_lastMusicSnap.HasSession && _lastMusicSnap.IsPlaying);

    private void OnMusicSnapshotUpdated(MusicPlaybackSnapshot snap)
    {
        bool prevPlaying = _wasMusicPlaying;
        _lastMusicSnap = snap;
        _wasMusicPlaying = snap.IsPlaying;
        _lyricCalibrator.UpdatePlaybackState(snap, _state.GlobalLyricOffsetMs);

        if (!_musicDemoEnabled)
        {
            _beatAnalyzer.SetActive(_state.MusicLinkEnabled && snap.HasSession && snap.IsPlaying);
        }

        // 更新专辑封面（哈希去重）
        if (snap.CoverBytes != null && !string.IsNullOrEmpty(snap.CoverHash) && snap.CoverHash != _currentCoverHash)
        {
            _currentCoverHash = snap.CoverHash;
            ApplyAlbumCover(snap.CoverBytes);
        }
        else if (!snap.HasSession || snap.CoverBytes == null)
        {
            if (!string.IsNullOrEmpty(_currentCoverHash))
            {
                _currentCoverHash = string.Empty;
                MusicCoverArtEllipse.Visibility = Visibility.Collapsed;
                MusicCoverFallback.Visibility = Visibility.Visible;
            }
        }

        if (!prevPlaying && snap.IsPlaying && _state.MusicLinkEnabled && _mood == PetMood.Sleep)
        {
            SetMood(PetMood.Idle, null, false);
        }

        if (prevPlaying && !snap.IsPlaying && snap.HasSession && !_musicDemoEnabled && _state.MusicLinkEnabled && _isDjDeckActive)
        {
            ShowBubble(PetDialogues.Pick(PetDialogues.MusicPauseLines), 3.6);
        }

        UpdateMusicCapsuleVisibility();
        RefreshMusicCapsuleText();
    }

    private void OnMusicTrackChanged(MusicPlaybackSnapshot snap)
    {
        _currentLyrics = null;
        _calibratorStatusText = string.Empty;
        _lyricCalibrator.StopSession();
        _lastLyricHumAt = DateTime.UtcNow;

        // 若本地全局偏移为 0 且尚未记忆该歌残差偏移，只读继承原版 AppleMusicLyrics 的已校准单曲偏移
        if (_state.GlobalLyricOffsetMs == 0
            && !_state.LyricOffsetsMs.ContainsKey(snap.SongKey)
            && MiniLyricsService.TryReadExternalSongOffsetMs(snap.SongKey, out int extOffMs)
            && extOffMs != 0)
        {
            _state.LyricOffsetsMs[snap.SongKey] = extOffMs;
            _state.Save();
        }
        _lyricCalibrator.UpdatePlaybackState(snap, _state.GlobalLyricOffsetMs);
        RefreshOffsetBadge();
        UpdateLyricsSourceStatusUi();
        RefreshMusicCapsuleText();

        // 异步拉取多源逐字歌词（不阻塞 UI）
        try { _lyricsCts?.Cancel(); } catch { }
        try { _lyricsCts?.Dispose(); } catch { }
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;
        string songKey = snap.SongKey;
        string title = snap.Title;
        string artist = snap.Artist;
        double durMs = snap.DurationMs;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var doc = await _lyricsService.ResolveAsync(songKey, title, artist, durMs, ct);
            if (ct.IsCancellationRequested || _musicClosing) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_lastMusicSnap.SongKey == songKey)
                {
                    _currentLyrics = doc;
                    UpdateLyricsSourceStatusUi();
                    RefreshMusicCapsuleText();
                    if (doc is { Lines.Count: >= 4 } && _lastMusicSnap.IsPlaying)
                    {
                        _lyricCalibrator.StartForTrack(songKey, doc, manualTrigger: false, existingOffsetMs: GetSingleTrackLyricResidualMs());
                    }
                }
            });
        }, ct);

        // 切歌报幕气泡（防抖 1.2s）
        if (_state.MusicLinkEnabled && snap.IsPlaying && !_musicDemoEnabled
            && snap.SongKey != _lastTrackAnnouncedKey
            && (DateTime.UtcNow - _lastTrackAnnounceAt).TotalSeconds >= 1.2)
        {
            _lastTrackAnnouncedKey = snap.SongKey;
            _lastTrackAnnounceAt = DateTime.UtcNow;
            string prefix = _isMusicHypeVisual
                ? PetDialogues.Pick(PetDialogues.MusicTrackSwitchHypeLines)
                : PetDialogues.Pick(PetDialogues.MusicTrackSwitchChillLines);
            string artistTail = string.IsNullOrWhiteSpace(snap.Artist) ? "" : $" - {snap.Artist}";
            ShowBubble($"{prefix}\n正在播放：《{snap.Title}》{artistTail}", 4.6);
            SpawnMusicNote();
            SpawnMusicNote();
        }
    }

    private void ApplyAlbumCover(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            MusicCoverBrush.ImageSource = bmp;
            MusicCoverArtEllipse.Visibility = Visibility.Visible;
            MusicCoverFallback.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void UpdateMusicCapsuleVisibility()
    {
        bool hasMusic = _musicDemoEnabled || _lastMusicSnap.HasSession;
        MusicCapsule.Visibility = (_state.ShowMusicCapsule && hasMusic) ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleDesktopLyrics.Foreground = new SolidColorBrush(_state.ShowDesktopLyrics
            ? WpfColor.FromRgb(158, 232, 255)
            : WpfColor.FromRgb(156, 166, 200));

        if (_lyricsOverlay != null)
        {
            bool showOverlay = _state.ShowDesktopLyrics && hasMusic;
            if (showOverlay && !_lyricsOverlay.IsVisible)
            {
                _lyricsOverlay.Show();
                PushDesktopLyricsOverlay();
            }
            else if (!showOverlay && _lyricsOverlay.IsVisible)
            {
                _lyricsOverlay.Hide();
            }
        }
    }

    private void ToggleDesktopLyrics()
    {
        _state.ShowDesktopLyrics = !_state.ShowDesktopLyrics;
        _state.Save();
        UpdateMusicCapsuleVisibility();
        ShowBubble(_state.ShowDesktopLyrics
            ? "🎤 独立大字桌面歌词已开启！播放音乐或演示模式即可看到扫光歌词~"
            : "已隐藏独立大字桌面歌词。", 3.6, force: true);
    }

    private void BtnToggleDesktopLyrics_Click(object sender, RoutedEventArgs e)
    {
        ToggleDesktopLyrics();
    }

    private void UpdateMusicRhythmFrame(double dt)
    {
        bool playing = IsEffectiveMusicPlaying();
        _lastAudioMetrics = _beatAnalyzer.GetSnapshot(dt);

        // 判断目标 Vibe（燃曲 DJ / 慢歌耳机 / 关闭）
        bool atWorkDesk = _deskStage != WorkDeskStage.None || _mood == PetMood.Work;
        bool wantProps = _state.MusicLinkEnabled && playing && _state.MusicVibeMode != MusicVibePreference.Off
            && !_isDragging && _mood is not (PetMood.Angry or PetMood.Sleep);

        bool targetHype = _state.MusicVibeMode switch
        {
            MusicVibePreference.HypeDj => true,
            MusicVibePreference.ChillHeadphones => false,
            _ => _lastAudioMetrics.IsHype
        };

        bool prevHype = _isMusicHypeVisual;
        _isMusicHypeVisual = wantProps && targetHype;

        // 坐桌办公时保留星空耳机陪伴敲代码，但不升起 DJ 打碟台避免与办公桌冲突！
        bool showHeadphones = wantProps;
        bool showSunglasses = wantProps && _isMusicHypeVisual && !atWorkDesk;
        _isDjDeckActive = wantProps && _isMusicHypeVisual && !atWorkDesk && _is3DActive;

        if (!prevHype && _isMusicHypeVisual && !atWorkDesk && _state.MusicLinkEnabled && playing)
        {
            ShowBubble(PetDialogues.Pick(PetDialogues.MusicDjDropLines), 4.0);
            SpawnMusicNote();
            SpawnMusicNote();
        }

        // 平滑升降 3D DJ 打碟台
        double deckTarget = _isDjDeckActive ? 1.0 : 0.0;
        if (_djDeckProgress < deckTarget)
            _djDeckProgress = Math.Min(deckTarget, _djDeckProgress + dt / 0.48);
        else if (_djDeckProgress > deckTarget)
            _djDeckProgress = Math.Max(deckTarget, _djDeckProgress - dt / 0.42);

        if (_musicProps != null && _is3DActive)
        {
            if (_djDeckProgress > 0.005)
            {
                if (DjDeckVisual.Content == null) DjDeckVisual.Content = _musicProps.DjDeckGroup;
                _musicProps.SetDeckProgress(EaseInOut(_djDeckProgress));
            }
            else if (DjDeckVisual.Content != null)
            {
                DjDeckVisual.Content = null;
            }

            _musicProps.UpdateAudioVisuals(
                dt, showHeadphones, showSunglasses,
                _lastAudioMetrics.Bands7, _lastAudioMetrics.BeatPulse,
                _lastAudioMetrics.Energy, playing);
        }

        // 节拍轻跃偏移
        double targetBounce = (wantProps && !atWorkDesk)
            ? _lastAudioMetrics.BeatPulse * (_isMusicHypeVisual ? 0.022 : 0.008)
            : 0;
        _beatBounceOffset += (targetBounce - _beatBounceOffset) * Math.Min(1.0, dt * 18.0);

        // 鼓点音符粒子
        if (wantProps && _lastAudioMetrics.BeatPulse > (_isMusicHypeVisual ? 0.68 : 0.78)
            && (DateTime.UtcNow - _lastBeatNoteAt).TotalMilliseconds >= (_isMusicHypeVisual ? 420 : 1100))
        {
            _lastBeatNoteAt = DateTime.UtcNow;
            SpawnMusicNote();
        }

        // 封面唱片缓旋
        if (playing && MusicCapsule.Visibility == Visibility.Visible)
        {
            _coverSpinDeg = (_coverSpinDeg + (_isMusicHypeVisual ? 52.0 : 24.0) * dt) % 360.0;
            MusicCoverRotate.Angle = _coverSpinDeg;
        }

        // 演示模式推进扫光时钟
        if (_musicDemoEnabled)
        {
            _demoLyricClock += dt;
        }

        // 每帧 60fps 推送大字桌面歌词扫光进度（仅在浮窗可见时调用，极轻盈）
        if (_lyricsOverlay is { IsVisible: true })
        {
            PushDesktopLyricsOverlay();
        }

        // 每 ~140ms 刷新一次底部胶囊歌词行和进度条
        if (MusicCapsule.Visibility == Visibility.Visible
            && (DateTime.UtcNow - _lastMusicHudUpdateAt).TotalMilliseconds >= 140)
        {
            _lastMusicHudUpdateAt = DateTime.UtcNow;
            RefreshMusicCapsuleText();
        }
    }

    private int GetSingleTrackLyricResidualMs()
    {
        string key = _lastMusicSnap.SongKey;
        if (string.IsNullOrEmpty(key) || _state.LyricOffsetsMs == null) return 0;
        return _state.LyricOffsetsMs.TryGetValue(key, out int val) ? val : 0;
    }

    private int GetEffectiveLyricOffsetMs() =>
        _state.GlobalLyricOffsetMs + GetSingleTrackLyricResidualMs();

    private void RefreshOffsetBadge()
    {
        int residual = GetSingleTrackLyricResidualMs();
        _lyricsOverlay?.UpdateOffsetBadge(GetEffectiveLyricOffsetMs(), _state.GlobalLyricOffsetMs, residual);
    }

    private void AdjustCurrentLyricOffset(int deltaMs, bool reset)
    {
        string key = _lastMusicSnap.SongKey;
        if (reset)
        {
            _state.GlobalLyricOffsetMs = 0;
            if (!string.IsNullOrEmpty(key)) _state.LyricOffsetsMs.Remove(key);
        }
        else
        {
            _state.GlobalLyricOffsetMs = Math.Clamp(_state.GlobalLyricOffsetMs + deltaMs, -15000, 15000);
        }
        _state.Save();
        _lyricCalibrator.UpdatePlaybackState(_lastMusicSnap, _state.GlobalLyricOffsetMs);
        RefreshOffsetBadge();
        PushDesktopLyricsOverlay();
        RefreshMusicCapsuleText();
    }

    private void UpdateLyricsSourceStatusUi()
    {
        if (_lyricsOverlay == null) return;
        if (_musicDemoEnabled) { _lyricsOverlay.UpdateSourceStatus("演示模式"); return; }
        string src = _currentLyrics?.SourceBadge ?? "";
        string cal = _calibratorStatusText;
        string text = (string.IsNullOrEmpty(src), string.IsNullOrEmpty(cal)) switch
        {
            (false, false) => $"{src} · {cal}",
            (false, true) => src,
            (true, false) => cal,
            _ => ""
        };
        _lyricsOverlay.UpdateSourceStatus(text);
    }

    private void SetLyricTranslationMode(LyricTranslationMode mode)
    {
        _state.LyricTranslationMode = mode;
        _state.Save();
        _lyricsOverlay?.UpdateTranslationModeBadge(mode);
        PushDesktopLyricsOverlay();
        RefreshMusicCapsuleText();
        string tip = mode switch
        {
            LyricTranslationMode.Romanization => "🌐 歌词副行已切换为：罗马音 / 音译优先",
            LyricTranslationMode.TranslationAndRoman => "🌐 歌词副行已切换为：罗马音 + 译文双显",
            LyricTranslationMode.NextLineOnly => "🌐 歌词副行已切换为：仅下一句预告（关闭翻译）",
            LyricTranslationMode.OriginalOnly => "🌐 歌词已切换为：纯净单行原文",
            _ => "🌐 歌词副行已切换为：译文优先"
        };
        ShowBubble(tip, 2.8, force: true);
    }

    private string ResolveSubLine(LyricLine cur, string nextMain, out bool isSubTranslation)
    {
        switch (_state.LyricTranslationMode)
        {
            case LyricTranslationMode.Romanization:
                if (!string.IsNullOrWhiteSpace(cur.Romanization)) { isSubTranslation = true; return cur.Romanization!; }
                if (!string.IsNullOrWhiteSpace(cur.Translation)) { isSubTranslation = true; return cur.Translation!; }
                isSubTranslation = false;
                return nextMain;

            case LyricTranslationMode.TranslationAndRoman:
                bool hasR = !string.IsNullOrWhiteSpace(cur.Romanization);
                bool hasT = !string.IsNullOrWhiteSpace(cur.Translation);
                if (hasR && hasT) { isSubTranslation = true; return $"{cur.Romanization} · {cur.Translation}"; }
                if (hasR) { isSubTranslation = true; return cur.Romanization!; }
                if (hasT) { isSubTranslation = true; return cur.Translation!; }
                isSubTranslation = false;
                return nextMain;

            case LyricTranslationMode.NextLineOnly:
                isSubTranslation = false;
                return nextMain;

            case LyricTranslationMode.OriginalOnly:
                isSubTranslation = false;
                return "";

            default: // Translation
                if (!string.IsNullOrWhiteSpace(cur.Translation)) { isSubTranslation = true; return cur.Translation!; }
                isSubTranslation = false;
                return nextMain;
        }
    }

    private string FormatCapsuleLyricLine(LyricLine line)
    {
        return _state.LyricTranslationMode switch
        {
            LyricTranslationMode.OriginalOnly or LyricTranslationMode.NextLineOnly => $"♪ {line.Text}",
            LyricTranslationMode.Romanization => !string.IsNullOrWhiteSpace(line.Romanization)
                ? $"♪ {line.Text} · {line.Romanization}"
                : (!string.IsNullOrWhiteSpace(line.Translation) ? $"♪ {line.Text} · {line.Translation}" : $"♪ {line.Text}"),
            LyricTranslationMode.TranslationAndRoman => (string.IsNullOrWhiteSpace(line.Romanization), string.IsNullOrWhiteSpace(line.Translation)) switch
            {
                (false, false) => $"♪ {line.Text} · {line.Romanization} / {line.Translation}",
                (false, true) => $"♪ {line.Text} · {line.Romanization}",
                (true, false) => $"♪ {line.Text} · {line.Translation}",
                _ => $"♪ {line.Text}"
            },
            _ => string.IsNullOrWhiteSpace(line.Translation) ? $"♪ {line.Text}" : $"♪ {line.Text} · {line.Translation}"
        };
    }

    private void PushDesktopLyricsOverlay()
    {
        if (_lyricsOverlay == null) return;

        if (_musicDemoEnabled)
        {
            var pool = _musicDemoHype ? DemoDjLyrics : DemoChillLyrics;
            double lineDur = _musicDemoHype ? 3.8 : 4.8;
            int idx = (int)(_demoLyricClock / lineDur) % pool.Length;
            double prog = (_demoLyricClock % lineDur) / lineDur;
            string songHdr = _musicDemoHype ? "赛博 DJ 演示节奏 · 128 BPM" : "星空 Lo-Fi 演示旋律 · 78 BPM";
            string badge = _musicDemoHype ? "🎛 128" : "🎧 惬意";
            string demoSub = _state.LyricTranslationMode == LyricTranslationMode.OriginalOnly ? "" : pool[idx].Sub;
            _lyricsOverlay.UpdateLyricsDisplay(
                songHdr, isPlaying: true, isHype: _musicDemoHype, badgeText: badge,
                mainLine: pool[idx].Main, subLine: demoSub,
                isSubTranslation: true, lineProgress01: prog,
                lineSignature: $"demo:{_musicDemoHype}:{idx}:{(int)_state.LyricTranslationMode}");
            return;
        }

        if (!_lastMusicSnap.HasSession) return;

        string artist = string.IsNullOrWhiteSpace(_lastMusicSnap.Artist) ? _lastMusicSnap.SourceLabel : _lastMusicSnap.Artist;
        string header = $"{_lastMusicSnap.Title} · {artist}";
        string badgeText = !_lastMusicSnap.IsPlaying
            ? "⏸ 暂停"
            : _isMusicHypeVisual
                ? (_lastAudioMetrics.EstimatedBpm > 50 ? $"🎛 {(int)Math.Round(_lastAudioMetrics.EstimatedBpm)}" : "🎛 DJ")
                : "🎧 惬意";

        double posMs = Math.Max(0, _lastMusicSnap.GetEstimatedPositionMs() + GetEffectiveLyricOffsetMs());
        int lineIdx = MiniLyricsService.GetActiveLineIndex(_currentLyrics, posMs);
        if (_currentLyrics != null && lineIdx >= 0 && lineIdx < _currentLyrics.Lines.Count)
        {
            var cur = _currentLyrics.Lines[lineIdx];
            double progress = MiniLyricsService.ComputeLineSweepProgress(cur, posMs);
            string nextMain = "";
            for (int k = lineIdx + 1; k < _currentLyrics.Lines.Count; k++)
            {
                if (!_currentLyrics.Lines[k].IsBg) { nextMain = _currentLyrics.Lines[k].Text; break; }
            }
            string sub = ResolveSubLine(cur, nextMain, out bool isSubTrans);
            _lyricsOverlay.UpdateLyricsDisplay(
                header, _lastMusicSnap.IsPlaying, _isMusicHypeVisual, badgeText,
                cur.Text, sub, isSubTranslation: isSubTrans, lineProgress01: progress,
                lineSignature: $"{_lastMusicSnap.SongKey}:{lineIdx}:{(int)_state.LyricTranslationMode}");
        }
        else if (_currentLyrics != null && _currentLyrics.Lines.Count > 0)
        {
            // 前奏等待第一句时预告首句
            _lyricsOverlay.UpdateLyricsDisplay(
                header, _lastMusicSnap.IsPlaying, _isMusicHypeVisual, badgeText,
                _lastMusicSnap.Title, $"♪ 即将开始：{_currentLyrics.Lines[0].Text}",
                isSubTranslation: false, lineProgress01: 1.0,
                lineSignature: $"{_lastMusicSnap.SongKey}:intro");
        }
        else
        {
            _lyricsOverlay.UpdateLyricsDisplay(
                header, _lastMusicSnap.IsPlaying, _isMusicHypeVisual, badgeText,
                _lastMusicSnap.Title, $"{_lastMusicSnap.SourceLabel} · {artist}",
                isSubTranslation: false, lineProgress01: 1.0,
                lineSignature: $"{_lastMusicSnap.SongKey}:nolyric");
        }
    }

    private void RefreshMusicCapsuleText()
    {
        if (_musicDemoEnabled)
        {
            MusicTitleText.Text = _musicDemoHype ? "赛博 DJ 演示节奏 (128 BPM)" : "星空 Lo-Fi 演示旋律 (78 BPM)";
            MusicLyricText.Text = _musicDemoHype ? "♪ 跟着发光 EQ 频谱柱一起点头蹦迪！" : "♪ 戴上星空耳机，伴着温柔鼓点轻轻摇摆~";
            MusicProgressBar.Width = 274.0 * ((_elapsed * 0.08) % 1.0);
            UpdateVibeBadge(true, _musicDemoHype);
            return;
        }

        if (!_lastMusicSnap.HasSession)
        {
            MusicTitleText.Text = "等待播放音乐…";
            MusicLyricText.Text = "播放音乐或右键开启演示模式~";
            MusicProgressBar.Width = 0;
            UpdateVibeBadge(false, false);
            return;
        }

        MusicTitleText.Text = _lastMusicSnap.Title;
        BtnMusicPlayPause.Content = _lastMusicSnap.IsPlaying ? "⏸" : "▶";
        UpdateVibeBadge(_lastMusicSnap.IsPlaying, _isMusicHypeVisual);

        double posMs = _lastMusicSnap.GetEstimatedPositionMs();
        double durMs = _lastMusicSnap.DurationMs;
        MusicProgressBar.Width = durMs > 1000 ? Math.Clamp(274.0 * (posMs / durMs), 0, 274.0) : 0;

        double lyricPosMs = Math.Max(0, posMs + GetEffectiveLyricOffsetMs());
        int lineIdx = MiniLyricsService.GetActiveLineIndex(_currentLyrics, lyricPosMs);
        if (_currentLyrics != null && lineIdx >= 0 && lineIdx < _currentLyrics.Lines.Count)
        {
            var line = _currentLyrics.Lines[lineIdx];
            MusicLyricText.Text = FormatCapsuleLyricLine(line);

            // 定期用气泡哼唱当前这句歌词（避免和监控卡片叠在一起）
            if (_state.MusicLyricBubblesEnabled && _lastMusicSnap.IsPlaying && !_state.MuteBubbles
                && MonitorCard.Visibility != Visibility.Visible
                && line.Text.Length is >= 4 and <= 36
                && (DateTime.UtcNow - _lastLyricHumAt).TotalSeconds >= 22)
            {
                _lastLyricHumAt = DateTime.UtcNow;
                string humSub = ResolveSubLine(line, "", out bool isHumSub);
                string hum = (!isHumSub || string.IsNullOrWhiteSpace(humSub))
                    ? $"♪ “{line.Text}” ~"
                    : $"♪ “{line.Text}”\n{humSub}";
                ShowBubble(hum, 4.4);
            }
        }
        else
        {
            string artist = string.IsNullOrWhiteSpace(_lastMusicSnap.Artist) ? _lastMusicSnap.SourceLabel : _lastMusicSnap.Artist;
            MusicLyricText.Text = $"{_lastMusicSnap.SourceLabel} · {artist}";
        }
    }

    private void UpdateVibeBadge(bool isPlaying, bool isHype)
    {
        if (!isPlaying)
        {
            MusicVibeBadgeText.Text = "⏸ 暂停";
            MusicVibeBadgeText.Foreground = new SolidColorBrush(WpfColor.FromRgb(186, 194, 224));
            MusicVibeBadge.Background = new SolidColorBrush(WpfColor.FromArgb(52, 160, 170, 210));
        }
        else if (isHype)
        {
            MusicVibeBadgeText.Text = _lastAudioMetrics.EstimatedBpm > 50
                ? $"🎛 {(int)Math.Round(_lastAudioMetrics.EstimatedBpm)}"
                : "🎛 DJ";
            MusicVibeBadgeText.Foreground = new SolidColorBrush(WpfColor.FromRgb(255, 168, 232));
            MusicVibeBadge.Background = new SolidColorBrush(WpfColor.FromArgb(62, 232, 86, 200));
        }
        else
        {
            MusicVibeBadgeText.Text = "🎧 惬意";
            MusicVibeBadgeText.Foreground = new SolidColorBrush(WpfColor.FromRgb(156, 232, 255));
            MusicVibeBadge.Background = new SolidColorBrush(WpfColor.FromArgb(52, 90, 200, 250));
        }
    }

    private void SetMusicVibe(MusicVibePreference pref)
    {
        _state.MusicVibeMode = pref;
        _state.Save();
        string tip = pref switch
        {
            MusicVibePreference.HypeDj => "🎛 已锁定赛博墨镜 + DJ 打碟台！",
            MusicVibePreference.ChillHeadphones => "🎧 已锁定发光星空耳机模式~",
            _ => "✨ 已切回自动感知：慢歌戴耳机，燃曲自动升起 DJ 台！"
        };
        ShowBubble(tip, 3.8, force: true);
        RefreshMusicCapsuleText();
    }

    private void ToggleMusicDemo(bool hype)
    {
        if (_deskStage != WorkDeskStage.None) ForceResetWorkDeskImmediate();
        if (_mood == PetMood.Sleep) SetMood(PetMood.Idle, null, false);
        _hasMoveTarget = false;
        _musicDemoEnabled = true;
        _musicDemoHype = hype;
        _state.MusicLinkEnabled = true;
        _state.MusicVibeMode = hype ? MusicVibePreference.HypeDj : MusicVibePreference.ChillHeadphones;
        _beatAnalyzer.SetDemoMode(true, hype);
        UpdateMusicCapsuleVisibility();
        RefreshMusicCapsuleText();
        ShowBubble(hype
            ? "🎉 赛博 DJ 演示模式启动！看这 7 段发光 EQ 频谱柱和转盘~"
            : "🎧 慢歌星空耳机演示启动！跟着温柔节拍摇起来啦~", 4.6, force: true);
        SpawnMusicNote();
        SpawnMusicNote();
        SpawnMusicNote();
    }

    private void StopMusicDemo()
    {
        _musicDemoEnabled = false;
        _state.MusicVibeMode = MusicVibePreference.Auto;
        _beatAnalyzer.SetDemoMode(false, false);
        _beatAnalyzer.SetActive(_state.MusicLinkEnabled && _lastMusicSnap.HasSession && _lastMusicSnap.IsPlaying);
        UpdateMusicCapsuleVisibility();
        RefreshMusicCapsuleText();
        ShowBubble("⏹ 演示模式已关闭，回到真实听歌感知~", 3.5, force: true);
    }

    private void SpawnMusicNote()
    {
        string[] notes = ["♪", "♫", "♬", "♩"];
        var palette = new[]
        {
            WpfColor.FromRgb(82, 238, 255),
            WpfColor.FromRgb(178, 152, 255),
            WpfColor.FromRgb(255, 136, 222),
            WpfColor.FromRgb(138, 210, 255)
        };
        double cx = Width / 2.0 + (_rng.NextDouble() * 2 - 1) * (PetImage.Width * 0.34);
        double cy = Height - 64 - PetImage.Height * (0.58 + _rng.NextDouble() * 0.25);

        var tb = new TextBlock
        {
            Text = notes[_rng.Next(notes.Length)],
            Foreground = new SolidColorBrush(palette[_rng.Next(palette.Length)]),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Symbol"),
            FontWeight = FontWeights.Bold,
            FontSize = 13 + _rng.Next(5)
        };
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(0.95, 0.95));
        tg.Children.Add(new RotateTransform(_rng.Next(-16, 17)));
        tb.RenderTransform = tg;
        Canvas.SetLeft(tb, cx);
        Canvas.SetTop(tb, cy);
        ParticleCanvas.Children.Add(tb);

        _particles.Add(new Particle
        {
            Element = tb,
            X = cx,
            Y = cy,
            Vx = (_rng.NextDouble() * 2 - 1) * 28.0,
            Vy = -38.0 - _rng.NextDouble() * 26.0,
            Life = 1.65 + _rng.NextDouble() * 0.45,
            MaxLife = 2.0,
            Gravity = -5.0,
            Spin = (_rng.NextDouble() * 2 - 1) * 26.0,
            BaseScale = 1.0,
            DriftPhase = _rng.NextDouble() * Math.PI * 2.0,
            DriftAmp = 10.0
        });
    }

    private void MusicCapsule_MouseEnter(object sender, WpfMouseEventArgs e)
    {
        MusicCapsule.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
    }

    private void MusicCapsule_MouseLeave(object sender, WpfMouseEventArgs e)
    {
        MusicCapsule.BeginAnimation(OpacityProperty, new DoubleAnimation(0.80, TimeSpan.FromMilliseconds(220)));
    }

    private async void BtnMusicPrev_Click(object sender, RoutedEventArgs e)
    {
        if (!_musicDemoEnabled) await _musicMonitor.PreviousTrackAsync();
    }

    private async void BtnMusicPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_musicDemoEnabled)
        {
            StopMusicDemo();
            return;
        }
        await _musicMonitor.TogglePlayPauseAsync();
    }

    private async void BtnMusicNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_musicDemoEnabled) await _musicMonitor.NextTrackAsync();
        else ToggleMusicDemo(!_musicDemoHype);
    }

    private void BtnMusicVibeToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = _state.MusicVibeMode switch
        {
            MusicVibePreference.Auto => MusicVibePreference.ChillHeadphones,
            MusicVibePreference.ChillHeadphones => MusicVibePreference.HypeDj,
            _ => MusicVibePreference.Auto
        };
        if (_musicDemoEnabled)
        {
            ToggleMusicDemo(next == MusicVibePreference.HypeDj || (next == MusicVibePreference.Auto && !_musicDemoHype));
        }
        else
        {
            SetMusicVibe(next);
        }
    }
}
