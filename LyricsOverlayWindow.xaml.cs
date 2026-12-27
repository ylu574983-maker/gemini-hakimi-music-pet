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

    public event Action? PrevClicked;
    public event Action? PlayPauseClicked;
    public event Action? NextClicked;
    public event Action<bool>? LockToggled;
    public event Action? CloseRequested;
    public event Action<double>? FontSizeChanged;
    public event Action<int>? OffsetAdjusted;
    public event Action? OffsetResetRequested;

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

        // 切行时触发丝滑上浮淡入动效
        if (!string.Equals(_lastLineSig, lineSignature, StringComparison.Ordinal))
        {
            _lastLineSig = lineSignature;
            MainLyricText.Text = mainLine;
            SubLyricText.Text = subLine;
            SubLyricText.Visibility = string.IsNullOrWhiteSpace(subLine) ? Visibility.Collapsed : Visibility.Visible;
            SubLyricText.Opacity = isSubTranslation ? 0.96 : 0.72;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            MainLyricSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            MainLyricText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            if (!string.IsNullOrWhiteSpace(subLine))
            {
                SubLyricSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7.0, 0.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
            }
        }

        // 60fps 逐行水平渐变扫光进度（LinearGradientBrush 未冻结，可实时更新 Offset）
        double p = Math.Clamp(lineProgress01, 0.0, 1.0);
        double litEnd = Math.Clamp(p, 0.005, 0.985);
        double dimStart = Math.Clamp(litEnd + 0.032, litEnd + 0.002, 0.998);
        StopLitB.Offset = litEnd;
        StopDimA.Offset = dimStart;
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
    public void UpdateOffsetBadge(int offsetMs)
    {
        if (offsetMs == 0)
        {
            BtnOverlayOffsetReset.Content = "0.0s";
            BtnOverlayOffsetReset.Foreground = new SolidColorBrush(WpfColor.FromRgb(191, 203, 255));
        }
        else
        {
            double sec = offsetMs / 1000.0;
            BtnOverlayOffsetReset.Content = sec > 0 ? $"+{sec:0.0}s" : $"{sec:0.0}s";
            BtnOverlayOffsetReset.Foreground = new SolidColorBrush(WpfColor.FromRgb(255, 222, 138));
        }
    }

    private void BtnOffsetSlower_Click(object sender, RoutedEventArgs e) => OffsetAdjusted?.Invoke(-500);
    private void BtnOffsetReset_Click(object sender, RoutedEventArgs e) => OffsetResetRequested?.Invoke();
    private void BtnOffsetFaster_Click(object sender, RoutedEventArgs e) => OffsetAdjusted?.Invoke(+500);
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
