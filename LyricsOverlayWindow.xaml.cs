using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WpfColor = System.Windows.Media.Color;

namespace HakimiPet;

/// <summary>
/// 独立无边框置顶透明大字桌面歌词浮窗：
/// - 平时无框全透明，仅显示 28px 粗体主行（带 60fps 逐行渐变扫光）+ 副行（译文或下一句预告）；
/// - 鼠标悬停浮现暗紫毛玻璃控制栏，支持拖拽、调字号、切歌暂停、以及 Win32 鼠标点击穿透锁定。
/// </summary>
public partial class LyricsOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly PetState _state;
    private bool _clickThrough;
    private string _lastLineSig = string.Empty;
    private bool _isHypePalette;
    private double _mainTextWidth;
    private double _subTextWidth;
    private double _curMainScrollX;
    private double _curSubScrollX;
    private bool _mainHasOverflowMask;
    private bool _subHasOverflowMask;
    private bool _isToolbarMenuOpen;
    private long _lineChangedTickMs;
    private static readonly LinearGradientBrush EdgeFadeMask = CreateEdgeFadeMask();

    private static LinearGradientBrush CreateEdgeFadeMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0.5),
            EndPoint = new System.Windows.Point(1, 0.5)
        };
        mask.GradientStops.Add(new GradientStop(System.Windows.Media.Colors.Transparent, 0.0));
        mask.GradientStops.Add(new GradientStop(System.Windows.Media.Colors.Black, 0.04));
        mask.GradientStops.Add(new GradientStop(System.Windows.Media.Colors.Black, 0.96));
        mask.GradientStops.Add(new GradientStop(System.Windows.Media.Colors.Transparent, 1.0));
        mask.Freeze();
        return mask;
    }

    public event Action? PrevClicked;
    public event Action? PlayPauseClicked;
    public event Action? NextClicked;
    public event Action<bool>? LockToggled;
    public event Action? CloseRequested;
    public event Action<double>? FontSizeChanged;
    public event Action<int>? OffsetAdjusted;
    public event Action? OffsetResetRequested;
    public event Action? AutoCalibrateRequested;
    public event Action<LyricTranslationMode>? TranslationModeChanged;

    public LyricsOverlayWindow(PetState state)
    {
        InitializeComponent();
        _state = state;
        _clickThrough = state.DesktopLyricsClickThrough;

        ApplyFontSize(state.DesktopLyricsFontSize, notify: false);
        RestoreOrCenterPosition();

        SourceInitialized += (_, _) => ApplyWindowExStyles();
    }

    private void ApplyWindowExStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;
        if (_clickThrough) ex |= WS_EX_TRANSPARENT;
        else ex &= ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        BtnOverlayLock.Content = _clickThrough ? "🔒" : "🔓";
    }

    public void SetClickThrough(bool enabled)
    {
        _clickThrough = enabled;
        _state.DesktopLyricsClickThrough = enabled;
        _state.Save();
        ApplyWindowExStyles();
        if (enabled)
        {
            SetHoverChrome(false);
        }
    }

    public void ApplyFontSize(double size, bool notify = true)
    {
        double clamped = Math.Clamp(Math.Round(size), 18.0, 44.0);
        MainLyricText.FontSize = clamped;
        SubLyricText.FontSize = Math.Clamp(clamped * 0.54, 12.0, 22.0);
        Height = Math.Clamp(92.0 + clamped * 1.9, 130.0, 190.0);
        _state.DesktopLyricsFontSize = clamped;
        RecalculateLyricWidths();
        SnapScrollToInitial();
        if (notify)
        {
            _state.Save();
            FontSizeChanged?.Invoke(clamped);
        }
    }

    public void RestoreOrCenterPosition()
    {
        var wa = SystemParameters.WorkArea;
        if (_state.DesktopLyricsLeft.HasValue && _state.DesktopLyricsTop.HasValue)
        {
            Left = Math.Clamp(_state.DesktopLyricsLeft.Value, wa.Left - 80, wa.Right - Width + 80);
            Top = Math.Clamp(_state.DesktopLyricsTop.Value, wa.Top, wa.Bottom - Height);
        }
        else
        {
            CenterBottom(save: false);
        }
    }

    public void CenterBottom(bool save = true)
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - Width) * 0.5;
        Top = wa.Bottom - Height - 14;
        if (save)
        {
            _state.DesktopLyricsLeft = Left;
            _state.DesktopLyricsTop = Top;
            _state.Save();
        }
    }

    public void UpdateLyricsDisplay(
        string songHeader,
        bool isPlaying,
        bool isHype,
        string badgeText,
        string mainLine,
        string subLine,
        bool isSubTranslation,
        double lineProgress01,
        string lineSignature)
    {
        ToolbarSongText.Text = songHeader;
        BtnOverlayPlayPause.Content = isPlaying ? "⏸" : "▶";
        ToolbarVibeText.Text = badgeText;

        if (_isHypePalette != isHype)
        {
            _isHypePalette = isHype;
            if (isHype)
            {
                StopLitA.Color = WpfColor.FromRgb(255, 255, 255);
                StopLitB.Color = WpfColor.FromRgb(255, 136, 224);
                ToolbarVibeChip.Background = new SolidColorBrush(WpfColor.FromArgb(68, 225, 86, 198));
                ToolbarVibeText.Foreground = new SolidColorBrush(WpfColor.FromRgb(255, 178, 236));
            }
            else
            {
                StopLitA.Color = WpfColor.FromRgb(255, 255, 255);
                StopLitB.Color = WpfColor.FromRgb(123, 233, 255);
                ToolbarVibeChip.Background = new SolidColorBrush(WpfColor.FromArgb(62, 90, 200, 250));
                ToolbarVibeText.Foreground = new SolidColorBrush(WpfColor.FromRgb(156, 232, 255));
            }
        }

        // 切行时触发丝滑上浮淡入动效与长歌词宽度重测
        if (!string.Equals(_lastLineSig, lineSignature, StringComparison.Ordinal))
        {
            _lastLineSig = lineSignature;
            MainLyricText.Text = mainLine;
            SubLyricText.Text = subLine;
            SubLyricViewport.Visibility = string.IsNullOrWhiteSpace(subLine) ? Visibility.Collapsed : Visibility.Visible;
            SubLyricText.Opacity = isSubTranslation ? 0.96 : 0.72;

            RecalculateLyricWidths();
            _lineChangedTickMs = Environment.TickCount64;
            SnapScrollToInitial();

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            MainLyricSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(4.0, 0.0, TimeSpan.FromMilliseconds(95)) { EasingFunction = ease });
            MainLyricText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, 1.0, TimeSpan.FromMilliseconds(95)) { EasingFunction = ease });
            if (!string.IsNullOrWhiteSpace(subLine))
            {
                SubLyricSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(3.5, 0.0, TimeSpan.FromMilliseconds(105)) { EasingFunction = ease });
            }
        }

        // 60fps 逐字/逐行水平渐变扫光（以 p 为过渡中心，亮光前沿精准压在当前词上不拖尾）
        double p = Math.Clamp(lineProgress01, 0.0, 1.0);
        double litEnd = Math.Clamp(p - 0.012, 0.002, 0.985);
        double dimStart = Math.Clamp(p + 0.024, litEnd + 0.004, 0.998);
        StopLitB.Offset = litEnd;
        StopDimA.Offset = dimStart;

        // 长歌词随进度平滑横向滚动（静态行如前奏/无歌词则使用温柔往返慢滚）
        bool isStaticLine = lineSignature.EndsWith(":intro", StringComparison.Ordinal)
                            || lineSignature.EndsWith(":nolyric", StringComparison.Ordinal);
        double effectiveP = isStaticLine ? ComputeStaticPingPongProgress() : p;
        UpdateScrollAxis(MainLyricViewport, MainLyricScroll, _mainTextWidth, 724.0, effectiveP, 0.16, 0.72, ref _curMainScrollX, ref _mainHasOverflowMask);
        if (SubLyricViewport.Visibility == Visibility.Visible)
        {
            UpdateScrollAxis(SubLyricViewport, SubLyricScroll, _subTextWidth, 716.0, effectiveP, 0.15, 0.75, ref _curSubScrollX, ref _subHasOverflowMask);
        }
    }

    private void RecalculateLyricWidths()
    {
        var inf = new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity);
        MainLyricText.Measure(inf);
        _mainTextWidth = MainLyricText.DesiredSize.Width;
        SubLyricText.Measure(inf);
        _subTextWidth = SubLyricText.DesiredSize.Width;
    }

    private void SnapScrollToInitial()
    {
        double mainVpW = MainLyricViewport.ActualWidth > 10 ? MainLyricViewport.ActualWidth : 724.0;
        double subVpW = SubLyricViewport.ActualWidth > 10 ? SubLyricViewport.ActualWidth : 716.0;
        _curMainScrollX = _mainTextWidth <= mainVpW + 0.5 ? (mainVpW - _mainTextWidth) * 0.5 : 0.0;
        _curSubScrollX = _subTextWidth <= subVpW + 0.5 ? (subVpW - _subTextWidth) * 0.5 : 0.0;
        MainLyricScroll.X = _curMainScrollX;
        SubLyricScroll.X = _curSubScrollX;
    }

    private double ComputeStaticPingPongProgress()
    {
        // 1.5s 停留起点 → 5.5s 缓滚到末尾 → 1.5s 停留末尾 → 2.5s 缓回起点
        const double cycle = 11.0;
        double t = ((Environment.TickCount64 - _lineChangedTickMs) / 1000.0) % cycle;
        if (t < 1.5) return 0.0;
        if (t < 7.0) return (t - 1.5) / 5.5;
        if (t < 8.5) return 1.0;
        return 1.0 - (t - 8.5) / 2.5;
    }

    private static void UpdateScrollAxis(
        FrameworkElement viewport,
        TranslateTransform scrollTransform,
        double textW,
        double fallbackWidth,
        double progress,
        double holdStart,
        double panSpan,
        ref double curX,
        ref bool hasMask)
    {
        double vpW = viewport.ActualWidth > 10 ? viewport.ActualWidth : fallbackWidth;
        if (textW <= vpW + 0.5)
        {
            curX = (vpW - textW) * 0.5;
            scrollTransform.X = curX;
            if (hasMask)
            {
                viewport.OpacityMask = null;
                hasMask = false;
            }
        }
        else
        {
            double overflow = textW - vpW;
            double scrollT = Math.Clamp((progress - holdStart) / panSpan, 0.0, 1.0);
            double targetX = -overflow * scrollT;
            curX += (targetX - curX) * 0.22;
            scrollTransform.X = curX;
            if (!hasMask)
            {
                viewport.OpacityMask = EdgeFadeMask;
                hasMask = true;
            }
        }
    }

    private void SetHoverChrome(bool hovered)
    {
        if (hovered && !_clickThrough)
        {
            ChromeBorder.Background = new SolidColorBrush(WpfColor.FromArgb(204, 18, 22, 44));
            ChromeBorder.BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(165, 90, 220, 255),
                WpfColor.FromArgb(165, 255, 148, 218), 0);
            TopToolbar.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)));
        }
        else
        {
            ChromeBorder.Background = new SolidColorBrush(WpfColor.FromArgb(1, 0, 0, 0));
            ChromeBorder.BorderBrush = System.Windows.Media.Brushes.Transparent;
            TopToolbar.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
        }
    }

    private void ChromeBorder_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_clickThrough) SetHoverChrome(true);
    }

    private void ChromeBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isToolbarMenuOpen) return;
        SetHoverChrome(false);
    }

    private void ChromeBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_clickThrough || e.LeftButton != MouseButtonState.Pressed) return;
        // 避免点击顶部按钮时误触发 DragMove
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep)) return;
        try
        {
            DragMove();
            _state.DesktopLyricsLeft = Left;
            _state.DesktopLyricsTop = Top;
            _state.Save();
        }
        catch { }
    }

    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e) => PrevClicked?.Invoke();
    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseClicked?.Invoke();
    private void BtnNext_Click(object sender, RoutedEventArgs e) => NextClicked?.Invoke();
    public void UpdateOffsetBadge(int effectiveOffsetMs, int globalOffsetMs = 0, int trackResidualMs = 0)
    {
        if (effectiveOffsetMs == 0)
        {
            BtnOverlayOffsetReset.Content = "0.0s";
            BtnOverlayOffsetReset.Foreground = new SolidColorBrush(WpfColor.FromRgb(191, 203, 255));
        }
        else
        {
            double sec = effectiveOffsetMs / 1000.0;
            BtnOverlayOffsetReset.Content = sec > 0 ? $"+{sec:0.0}s" : $"{sec:0.0}s";
            BtnOverlayOffsetReset.Foreground = new SolidColorBrush(WpfColor.FromRgb(255, 222, 138));
        }
        static string Fmt(int ms) => ms == 0 ? "0.0s" : (ms > 0 ? $"+{ms / 1000.0:0.0}s" : $"{ms / 1000.0:0.0}s");
        BtnOverlayOffsetReset.ToolTip = $"当前总偏移 {Fmt(effectiveOffsetMs)}（全局 {Fmt(globalOffsetMs)} / 单曲残差 {Fmt(trackResidualMs)}）· 点击将全局与当前单曲归零";
    }

    public void UpdateSourceStatus(string text)
    {
        ToolbarStatusText.Text = text;
    }

    private void BtnOffsetSlower_Click(object sender, RoutedEventArgs e)
    {
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 500 : 200;
        OffsetAdjusted?.Invoke(-step);
    }

    private void BtnOffsetReset_Click(object sender, RoutedEventArgs e) => OffsetResetRequested?.Invoke();

    private void BtnOffsetFaster_Click(object sender, RoutedEventArgs e)
    {
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 500 : 200;
        OffsetAdjusted?.Invoke(+step);
    }

    public void UpdateTranslationModeBadge(LyricTranslationMode mode)
    {
        var (text, color, tip) = mode switch
        {
            LyricTranslationMode.Romanization => ("音", WpfColor.FromRgb(255, 223, 142), "副行模式：罗马音/音译优先 · 点击切换"),
            LyricTranslationMode.TranslationAndRoman => ("双", WpfColor.FromRgb(255, 184, 236), "副行模式：罗马音 + 译文双显 · 点击切换"),
            LyricTranslationMode.NextLineOnly => ("下", WpfColor.FromRgb(212, 220, 255), "副行模式：仅下一句预告（关闭翻译）· 点击切换"),
            LyricTranslationMode.OriginalOnly => ("纯", WpfColor.FromRgb(170, 180, 216), "副行模式：纯净单行原文 · 点击切换"),
            _ => ("译", WpfColor.FromRgb(158, 232, 255), "副行模式：译文优先（无译文时显示下一句）· 点击切换")
        };
        BtnOverlayTransMode.Content = text;
        BtnOverlayTransMode.Foreground = new SolidColorBrush(color);
        BtnOverlayTransMode.ToolTip = tip;
    }

    private void BtnTransMode_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = BtnOverlayTransMode,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        (LyricTranslationMode Mode, string Label)[] items =
        [
            (LyricTranslationMode.Translation, "译文优先（无译文显示下一句）"),
            (LyricTranslationMode.Romanization, "罗马音 / 音译优先"),
            (LyricTranslationMode.TranslationAndRoman, "罗马音 + 译文双显"),
            (LyricTranslationMode.NextLineOnly, "仅下一句预告（关闭翻译）"),
            (LyricTranslationMode.OriginalOnly, "纯净单行原文（隐藏副行）")
        ];
        foreach (var (mode, label) in items)
        {
            var captured = mode;
            var mi = new System.Windows.Controls.MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = _state.LyricTranslationMode == mode
            };
            mi.Click += (_, _) => TranslationModeChanged?.Invoke(captured);
            menu.Items.Add(mi);
        }
        menu.Opened += (_, _) => _isToolbarMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _isToolbarMenuOpen = false;
            if (!ChromeBorder.IsMouseOver) SetHoverChrome(false);
        };
        menu.IsOpen = true;
    }

    private void BtnAutoCalibrate_Click(object sender, RoutedEventArgs e) => AutoCalibrateRequested?.Invoke();
    private void BtnFontDown_Click(object sender, RoutedEventArgs e) => ApplyFontSize(_state.DesktopLyricsFontSize - 2.0);
    private void BtnFontUp_Click(object sender, RoutedEventArgs e) => ApplyFontSize(_state.DesktopLyricsFontSize + 2.0);
    private void BtnLock_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_clickThrough;
        SetClickThrough(next);
        LockToggled?.Invoke(next);
    }
    private void BtnClose_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
