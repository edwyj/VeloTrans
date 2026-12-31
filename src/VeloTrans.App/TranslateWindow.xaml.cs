using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VeloTrans.App.Translation;
using VeloTrans.Core;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;
using VeloTrans.Engine.Ocr;
using VeloTrans.Win32;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfInput = System.Windows.Input;
using WpfMedia = System.Windows.Media;
using WpfPrimitives = System.Windows.Controls.Primitives;

namespace VeloTrans.App;

/// <summary>语种选择器的一项；<see cref="ToString"/> 即界面显示名（模板的 SelectionBoxItem 直接使用）。</summary>
internal sealed record LanguageOption(Language Value)
{
    public static IReadOnlyList<LanguageOption> All { get; } =
    [
        new(Language.Auto),
        new(Language.Chinese),
        new(Language.English),
        new(Language.Japanese),
    ];

    public string DisplayName => Value switch
    {
        Language.Auto => "自动",
        Language.Chinese => "中文",
        Language.English => "英文",
        Language.Japanese => "日文",
        _ => Value.ToString(),
    };

    public override string ToString() => DisplayName;
}

/// <summary>
/// Win11 原生 Acrylic 毛玻璃单卡片翻译浮窗。常驻隐藏，呼出时零闪烁定位与轻柔入场。
/// 翻译逻辑全部在 <see cref="TranslateSession"/>，本类只负责界面、焦点、材质与显隐。
/// </summary>
public partial class TranslateWindow : Wpf.Window
{
    public const double MinPopupWidth = 380;
    public const double MaxPopupWidth = 860;
    public const double MinOutputMaxHeight = 140;
    public const double MaxOutputMaxHeight = 540;

    private static readonly TimeSpan HintDuration = TimeSpan.FromMilliseconds(1400);
    private static readonly TimeSpan CopyFlashDuration = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(16);
    private const int FocusPollMaxTicks = 25; // 约 400ms：等待修饰键抬起再聚焦输入框

    private const string MutedBrush = "MutedBrush";
    private const string AccentBrush = "AccentBrush";
    private const string GpuBrush = "GpuBrush";
    private const string CpuBrush = "CpuBrush";
    private const string WarnBrush = "WarnBrush";
    private const string ErrorBrush = "ErrorBrush";
    private const string ChipBrush = "ChipBrush";
    private const string ActiveChipBrush = "ActiveChipBrush";
    private const string SuccessChipBrush = "SuccessChipBrush";

    private readonly ILlmEngine _engine;
    private readonly ITtsEngine? _tts;
    private readonly TranslateSession _session;
    private readonly OutsideClickDismissTracker _dismissTracker = new(requiredOutsideClicks: 2);
    private readonly OutsideClickDismissWatcher _outsideClickWatcher = new();
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _hintTimer;
    private readonly DispatcherTimer _copySourceFlashTimer;
    private readonly record struct SessionUiEvent(TranslateSessionState? State, string? Delta);

    private readonly DispatcherTimer _copyOutputFlashTimer;
    private readonly ConcurrentQueue<SessionUiEvent> _sessionEvents = new();

    private enum SpeakSide { None, Source, Output }
    private SpeakSide _speakSide;
    private int _speakGeneration;

    private string? _rawBeforeMerge;
    private bool _applyingMerge;
    private bool _ocrPendingActive;
    private bool _suppressLanguageChange;
    private bool _suppressVolumeChange;
    private double _ttsVolume = 1.0;

    private bool _preferCollapseSource;
    private bool _sourceCollapsedNow;
    private bool _acrylicEnabled;
    private bool _isResizing;
    private int _dragStartCursorX;
    private int _dragStartCursorY;
    private double _dragStartDpiX = 1.0;
    private double _dragStartDpiY = 1.0;
    private double _dragStartWidth;
    private double _dragStartOutputHeight;
    private double _dragStartSourceHeight;

    private EngineStatusSnapshot _engineStatus = EngineStatusSnapshot.Initial;
    private TranslateSessionState? _sessionState;
    private int _flushScheduled;

    private bool _ready;
    private bool _detached;
    private int _focusTicks;
    private bool _hasSavedPosition;
    private double _savedLeft;
    private double _savedTop;
    private ThemeManager? _theme;
    private string? _hintBrushKey;

    public TranslateWindow(
        ILlmEngine engine,
        bool pinned = false,
        ITtsEngine? tts = null,
        double initialWidth = 480,
        double initialOutputMaxHeight = 280,
        bool collapseSource = false,
        double initialTtsVolume = 1.0)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _tts = tts;
        _session = new TranslateSession(engine);

        InitializeComponent();

        Width = ClampWidth(initialWidth);
        OutputTextBox.MaxHeight = ClampOutputMaxHeight(initialOutputMaxHeight);
        _preferCollapseSource = collapseSource;
        SetTtsVolume(initialTtsVolume);

        SourceBox.ItemsSource = LanguageOption.All;
        TargetBox.ItemsSource = LanguageOption.All;
        SourceBox.SelectedIndex = 0;
        TargetBox.SelectedIndex = 0;
        PinButton.IsChecked = pinned;
        UpdatePinGlyph();
        UpdateSourceCollapseVisual();
        UpdateSourceHelpers();
        UpdateOutputVisibility();

        _focusTimer = new DispatcherTimer(FocusPollInterval, DispatcherPriority.Input, OnFocusTimerTick, Dispatcher);
        _hintTimer = new DispatcherTimer(HintDuration, DispatcherPriority.Background, OnHintTimerTick, Dispatcher);
        _copySourceFlashTimer = new DispatcherTimer(CopyFlashDuration, DispatcherPriority.Background, OnCopySourceFlashTick, Dispatcher);
        _copyOutputFlashTimer = new DispatcherTimer(CopyFlashDuration, DispatcherPriority.Background, OnCopyOutputFlashTick, Dispatcher);

        SourceInitialized += OnSourceInitialized;
        Activated += OnWindowActivated;
        PreviewKeyDown += OnWindowPreviewKeyDown;

        _session.DeltaReceived += OnSessionDelta;
        _session.StateChanged += OnSessionStateChanged;
        _engine.StatusChanged += OnEngineStatusChanged;

        _ready = true;
        ApplyEngineStatus(_engine.CurrentStatus);
    }

    /// <summary>请求打开设置窗（顶栏齿轮按钮）。</summary>
    public event Action? SettingsRequested;

    /// <summary>用户拖拽调整弹窗宽度 / 译文最大高度后触发。</summary>
    public event Action<double, double>? SizePreferenceChanged;

    /// <summary>用户切换「折叠 / 展开原文区」偏好后触发。</summary>
    public event Action<bool>? CollapseSourceChanged;

    /// <summary>用户拖动音量滑块时实时触发（0.0 ~ 1.0）。</summary>
    public event Action<double>? TtsVolumeChanged;

    /// <summary>音量弹窗关闭或退出时触发（0.0 ~ 1.0），用于落盘保存。</summary>
    public event Action<double>? TtsVolumeCommitted;

    /// <summary>从外部同步朗读音量（0.0 ~ 1.0，不触发回写事件）。</summary>
    public void SetTtsVolume(double volume)
    {
        double clamped = double.IsFinite(volume) ? Math.Clamp(volume, 0.0, 1.0) : 1.0;
        _ttsVolume = clamped;
        int percent = (int)Math.Round(clamped * 100.0);

        _suppressVolumeChange = true;
        try
        {
            VolumeSlider.Value = percent;
        }
        finally
        {
            _suppressVolumeChange = false;
        }

        UpdateVolumeVisual(percent);
    }

    private void UpdateVolumeVisual(int percent)
    {
        VolumePercentText.Text = $"{percent}%";
        VolumeButton.ToolTip = $"调节朗读音量 ({percent}%)";
        VolumeGlyph.Text = percent switch
        {
            <= 0 => "\uE74F",
            <= 33 => "\uE993",
            <= 66 => "\uE994",
            _ => "\uE995",
        };
    }

    /// <summary>是否置顶。置顶时不因失焦隐藏。</summary>
    public bool IsPinned => PinButton.IsChecked == true;

    /// <summary>从外部设置置顶状态（设置窗保存后调用）；触发与手动点击相同的状态处理。</summary>
    public void SetPinned(bool pinned) => PinButton.IsChecked = pinned;

    /// <summary>跟随主题管理器：主题切换后重新着色代码里直接设置的前景色与 DWM 深浅色亚克力。</summary>
    public void AttachTheme(ThemeManager theme)
    {
        if (ReferenceEquals(_theme, theme))
        {
            return;
        }

        if (_theme is not null)
        {
            _theme.ThemeChanged -= OnThemeChanged;
        }

        _theme = theme;
        theme.ThemeChanged += OnThemeChanged;
        ApplyBackdropBrushes();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
        if (Wpf.Interop.HwndSource.FromHwnd(hwnd) is { CompositionTarget: not null } source)
        {
            source.CompositionTarget.BackgroundColor = WpfMedia.Colors.Transparent;
        }

        _acrylicEnabled = AppNative.TryApplyWin11Acrylic(hwnd, IsDarkTheme());
        ApplyBackdropBrushes();
    }

    private bool IsDarkTheme() => _theme?.EffectiveTheme == AppTheme.Dark;

    private void ApplyBackdropBrushes()
    {
        if (_detached)
        {
            return;
        }

        nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            AppNative.SetImmersiveDarkMode(hwnd, IsDarkTheme());
        }

        if (_acrylicEnabled)
        {
            RootCard.Background = BrushOf("AcrylicOverlayBrush");
            RootCard.BorderBrush = BrushOf("AcrylicBorderBrush");
            // Win11 DWM 原生圆角裁切最锐利，外层边框不再重复圆角避免锯齿边。
            RootCard.CornerRadius = new Wpf.CornerRadius(0);
        }
        else
        {
            RootCard.Background = BrushOf("CardBrush");
            RootCard.BorderBrush = BrushOf("CardBorderBrush");
            RootCard.CornerRadius = new Wpf.CornerRadius(12);
        }
    }

    private void OnThemeChanged()
    {
        if (_detached)
        {
            return;
        }

        ApplyBackdropBrushes();

        if (_hintBrushKey is not null && HintText.Text.Length > 0)
        {
            HintText.Foreground = BrushOf(_hintBrushKey);
        }

        ApplyEngineStatus(_engineStatus);
        UpdateSpeakButtons();
        UpdateMergeButtonStyle();
        UpdateCopyButtonsForTheme();
    }

    /// <summary>预热：移到屏幕外不激活地显示一次再隐藏（兼容无 AllowsTransparency 的 Win11 Acrylic 窗口）。</summary>
    public void Prewarm()
    {
        if (_detached || IsVisible)
        {
            return;
        }

        double prevLeft = Left;
        double prevTop = Top;
        Wpf.WindowStartupLocation prevLoc = WindowStartupLocation;
        try
        {
            WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            ShowActivated = false;
            Show();
            UpdateLayout();
            Hide();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 浮窗预热失败（忽略）：{ex.Message}");
        }
        finally
        {
            WindowStartupLocation = prevLoc;
            Left = prevLeft;
            Top = prevTop;
            ShowActivated = true;
        }
    }

    /// <summary>呼出：显示窗口、激活，并把焦点交给原文输入框（全选，直接打字即可覆盖）。输入模式下临时展开原文区。</summary>
    public void ShowForInput()
    {
        _sourceCollapsedNow = false;
        ResetManualBoxHeights();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility();
        ShowCore(hint: null, isError: false, brushKey: null, focusInput: true);
    }

    /// <summary>同 <see cref="ShowForInput()"/>，并在提示条温和显示一条说明。</summary>
    public void ShowForInput(string hint)
    {
        ArgumentNullException.ThrowIfNull(hint);
        _sourceCollapsedNow = false;
        ResetManualBoxHeights();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility();
        ShowCore(hint, isError: false, brushKey: MutedBrush, focusInput: true);
    }

    /// <summary>
    /// 划词翻译：填入取到的选中文本，把浮窗放到光标旁，立即开始翻译（跳过防抖）。
    /// 遵循用户的「默认折叠原文」偏好。
    /// </summary>
    public void ShowForSelection(
        string text,
        double anchorX,
        double anchorY,
        WorkAreaDip workArea,
        PhysicalMonitorArea? physical = null)
    {
        if (_detached || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _ocrPendingActive = false;
        _sourceCollapsedNow = _preferCollapseSource;
        ResetManualBoxHeights();
        StopSpeaking();
        ResetMergeState();
        _session.Cancel();
        OutputTextBox.Clear();
        SourceTextBox.Text = text;
        SourceTextBox.Select(0, 0);
        SourceTextBox.ScrollToHome();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility(forceVisible: true);

        ShowAtAnchor(anchorX, anchorY, workArea, physical, hint: null, isError: false, brushKey: null);
        _session.RetranslateNow();
    }

    /// <summary>截图 OCR 正在识别时先在选区附近弹出卡片，给予即时视觉反馈。</summary>
    public void ShowForOcrPending(
        double anchorX,
        double anchorY,
        WorkAreaDip workArea,
        PhysicalMonitorArea? physical = null)
    {
        if (_detached)
        {
            return;
        }

        _ocrPendingActive = true;
        _sourceCollapsedNow = _preferCollapseSource;
        ResetManualBoxHeights();
        StopSpeaking();
        ResetMergeState();
        _session.Cancel();
        SourceTextBox.Clear();
        OutputTextBox.Clear();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility(forceVisible: true);

        ShowAtAnchor(anchorX, anchorY, workArea, physical, hint: "正在识别图片文字…", isError: false, brushKey: WarnBrush);
        TranslateStatusText.Text = "OCR 识别中…";
        TranslateStatusText.Foreground = BrushOf(WarnBrush);
    }

    /// <summary>
    /// OCR 识别完成：若识别中卡片仍可见，原地填入文本并开始翻译，绝不重新计算位置或翻转跳动；
    /// 仅在高度增加导致底边越过当前显示器底边时做最小向上微调。若用户已关闭卡片则不强行弹出。
    /// </summary>
    public void CompleteOcr(
        string text,
        double anchorX,
        double anchorY,
        WorkAreaDip workArea,
        PhysicalMonitorArea? physical = null)
    {
        if (_detached || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!_ocrPendingActive)
        {
            return;
        }

        _ocrPendingActive = false;
        if (!IsVisible)
        {
            ShowForSelection(text, anchorX, anchorY, workArea, physical);
            return;
        }

        StopSpeaking();
        ResetMergeState();
        _session.Cancel();
        OutputTextBox.Clear();
        HintText.Text = string.Empty;
        _hintTimer.Stop();
        SourceTextBox.Text = text;
        SourceTextBox.Select(0, 0);
        SourceTextBox.ScrollToHome();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility(forceVisible: true);
        _session.RetranslateNow();

        if (physical is not null)
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() => NudgeInsideBottomIfOverflow(physical)));
        }
    }

    /// <summary>OCR 未识别到文字或失败：若卡片已可见则原地提示，避免跳动。</summary>
    public void FailOcrInPlace(string message)
    {
        if (_detached)
        {
            return;
        }

        bool wasPendingVisible = _ocrPendingActive && IsVisible;
        _ocrPendingActive = false;

        if (wasPendingVisible)
        {
            ShowHint(message, isError: true);
            TranslateStatusText.Text = message;
            TranslateStatusText.Foreground = BrushOf(ErrorBrush);
            return;
        }

        ShowForInput(message);
    }

    private void ShowAtAnchor(
        double anchorX,
        double anchorY,
        WorkAreaDip workArea,
        PhysicalMonitorArea? physical,
        string? hint,
        bool isError,
        string? brushKey)
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = MeasurePopupHeight(width);

        if (physical is not null)
        {
            (int leftPx, int topPx) = MonitorBoundsHelper.ClampPopupPositionPhysical(
                physical.AnchorX,
                physical.AnchorY,
                width,
                height,
                physical.WorkArea,
                physical.DpiScale);

            Wpf.DpiScale currentDpi = WpfMedia.VisualTreeHelper.GetDpi(this);
            WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
            Left = leftPx / (currentDpi.DpiScaleX > 0 ? currentDpi.DpiScaleX : 1.0);
            Top = topPx / (currentDpi.DpiScaleY > 0 ? currentDpi.DpiScaleY : 1.0);

            ShowCore(hint, isError, brushKey, restoreSavedPosition: false, focusInput: false);

            nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
            ScreenCaptureHelper.SetWindowPhysicalPosition(hwnd, leftPx, topPx);
            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() =>
                {
                    if (!_detached && IsVisible && ScreenCaptureHelper.TryGetWindowPhysicalRect(hwnd, out PixelRect actual))
                    {
                        if (Math.Abs(actual.X - leftPx) > 2 || Math.Abs(actual.Y - topPx) > 2)
                        {
                            ScreenCaptureHelper.SetWindowPhysicalPosition(hwnd, leftPx, topPx);
                        }
                    }
                }));
            return;
        }

        (double left, double top) = MonitorBoundsHelper.ClampPopupPosition(
            anchorX, anchorY, width, height,
            workArea.Left, workArea.Top, workArea.Width, workArea.Height);

        WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
        Left = left;
        Top = top;
        ShowCore(hint, isError, brushKey, restoreSavedPosition: false, focusInput: false);
    }

    private void NudgeInsideBottomIfOverflow(PhysicalMonitorArea physical)
    {
        if (_detached || !IsVisible)
        {
            return;
        }

        nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
        if (!ScreenCaptureHelper.TryGetWindowPhysicalRect(hwnd, out PixelRect rect))
        {
            return;
        }

        int marginPx = (int)Math.Round(8 * (physical.DpiScale > 0 ? physical.DpiScale : 1.0));
        int maxBottom = physical.WorkArea.Y + physical.WorkArea.Height - marginPx;
        if (rect.Y + rect.Height > maxBottom)
        {
            int minTop = physical.WorkArea.Y + marginPx;
            int newTop = Math.Max(minTop, maxBottom - rect.Height);
            if (newTop != rect.Y)
            {
                ScreenCaptureHelper.SetWindowPhysicalPosition(hwnd, rect.X, newTop);
            }
        }
    }

    private double MeasurePopupHeight(double width)
    {
        try
        {
            if (Content is Wpf.FrameworkElement root)
            {
                root.Measure(new Wpf.Size(width, double.PositiveInfinity));
                return root.DesiredSize.Height;
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 浮窗高度测量失败（忽略）：{ex.Message}");
        }

        return ActualHeight > 0 ? ActualHeight : 300;
    }

    private void ShowCore(
        string? hint,
        bool isError,
        string? brushKey,
        bool restoreSavedPosition = true,
        bool focusInput = true)
    {
        if (_detached)
        {
            return;
        }

        bool becomingVisible = !IsVisible;
        if (becomingVisible)
        {
            try
            {
                if (restoreSavedPosition)
                {
                    RestoreSavedPosition();
                }

                Show();
                PlayShowAnimation();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 浮窗显示失败：{ex.Message}");
                return;
            }
        }

        if (hint is not null)
        {
            ShowHint(hint, isError, brushKey);
        }

        if (WindowState != Wpf.WindowState.Normal)
        {
            WindowState = Wpf.WindowState.Normal;
        }

        Topmost = true;
        Activate();
        if (!IsActive)
        {
            AppNative.SetForeground(new Wpf.Interop.WindowInteropHelper(this).Handle);
        }

        _dismissTracker.Reset();
        SyncOutsideClickWatcher();

        if (focusInput)
        {
            _focusTicks = 0;
            _focusTimer.Start();
        }
        else
        {
            _focusTimer.Stop();
            SourceTextBox.Select(0, 0);
            if (SourceTextBox.IsKeyboardFocusWithin)
            {
                WpfInput.Keyboard.Focus(this);
            }
        }
    }

    private void PlayShowAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(120);

        RootCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 1.0, duration) { EasingFunction = ease });
        CardSlideTransform.BeginAnimation(WpfMedia.TranslateTransform.YProperty, new DoubleAnimation(6.0, 0.0, duration) { EasingFunction = ease });
    }

    /// <summary>隐藏窗口并取消进行中的翻译流与朗读（Esc / 关闭按钮 / 连续两次点击外部）。</summary>
    public void HideCard()
    {
        _ocrPendingActive = false;
        _focusTimer.Stop();
        _dismissTracker.Reset();
        _outsideClickWatcher.Stop();
        VolumePopup.IsOpen = false;
        StopSpeaking();
        _session.Cancel();
        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>退出前调用：解除订阅、卸载鼠标钩子、取消请求与朗读、隐藏。此后窗口不再可用。</summary>
    public void PrepareForExit()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        _focusTimer.Stop();
        _hintTimer.Stop();
        _copySourceFlashTimer.Stop();
        _copyOutputFlashTimer.Stop();
        VolumePopup.IsOpen = false;
        _outsideClickWatcher.Dispose();
        StopSpeaking();
        _session.StateChanged -= OnSessionStateChanged;
        _session.DeltaReceived -= OnSessionDelta;
        _engine.StatusChanged -= OnEngineStatusChanged;
        _session.Cancel();
        while (_sessionEvents.TryDequeue(out _))
        {
        }

        if (IsVisible)
        {
            Hide();
        }
    }

    // ------------------------------------------------------------------ 界面事件

    private void TopBar_MouseLeftButtonDown(object sender, WpfInput.MouseButtonEventArgs e)
    {
        if (IsWithinInteractiveControl(e.OriginalSource as Wpf.DependencyObject))
        {
            return;
        }

        try
        {
            DragMove();
            _savedLeft = Left;
            _savedTop = Top;
            _hasSavedPosition = true;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static bool IsWithinInteractiveControl(Wpf.DependencyObject? source)
    {
        for (Wpf.DependencyObject? node = source; node is not null; node = WpfMedia.VisualTreeHelper.GetParent(node))
        {
            if (node is WpfControls.ComboBox or WpfPrimitives.ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    private void CloseButton_Click(object sender, Wpf.RoutedEventArgs e) => HideCard();

    private void SettingsButton_Click(object sender, Wpf.RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void PinButton_Changed(object sender, Wpf.RoutedEventArgs e)
    {
        UpdatePinGlyph();
        Topmost = true;
        _dismissTracker.Reset();
        SyncOutsideClickWatcher();
    }

    private void UpdatePinGlyph() => PinGlyph.Text = IsPinned ? "\uE840" : "\uE718";

    private void SyncOutsideClickWatcher()
    {
        if (_detached || !IsVisible || IsPinned)
        {
            _outsideClickWatcher.Stop();
            _dismissTracker.Reset();
            return;
        }

        _outsideClickWatcher.Start(OnGlobalMouseDown);
    }

    private void OnGlobalMouseDown(int screenPxX, int screenPxY)
    {
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            new Action(() => HandleGlobalMouseDown(screenPxX, screenPxY)));
    }

    private void HandleGlobalMouseDown(int screenPxX, int screenPxY)
    {
        if (_detached || !IsVisible || _isResizing)
        {
            return;
        }

        nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
        bool isInside = ScreenCaptureHelper.TryGetWindowPhysicalRect(hwnd, out PixelRect rect)
            && screenPxX >= rect.X
            && screenPxX < rect.X + rect.Width
            && screenPxY >= rect.Y
            && screenPxY < rect.Y + rect.Height;

        bool dropdownOpen = SourceBox.IsDropDownOpen || TargetBox.IsDropDownOpen || VolumePopup.IsOpen;
        if (_dismissTracker.RecordMouseDown(isInside, dropdownOpen, IsPinned))
        {
            HideCard();
        }
    }

    private void ToggleSourceButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        _sourceCollapsedNow = !_sourceCollapsedNow;
        _preferCollapseSource = _sourceCollapsedNow;
        UpdateSourceCollapseVisual();
        CollapseSourceChanged?.Invoke(_preferCollapseSource);
    }

    private void CollapsedSourceBar_Click(object sender, WpfInput.MouseButtonEventArgs e)
    {
        _sourceCollapsedNow = false;
        _preferCollapseSource = false;
        UpdateSourceCollapseVisual();
        CollapseSourceChanged?.Invoke(false);
        SourceTextBox.Focus();
    }

    private void UpdateSourceCollapseVisual()
    {
        bool hasText = !string.IsNullOrEmpty(SourceTextBox.Text);
        bool collapsed = _sourceCollapsedNow && hasText;

        SourceSection.Visibility = collapsed ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        CollapsedSourceBar.Visibility = collapsed ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        CollapsedSourceText.Text = hasText ? SourceTextBox.Text.Replace("\r", " ").Replace("\n", " ").Trim() : string.Empty;

        ToggleSourceButton.IsChecked = _preferCollapseSource;
        ToggleSourceGlyph.Text = collapsed ? "\uE70D" : "\uE70E";
        ToggleSourceButton.ToolTip = collapsed ? "展开原文区" : "折叠原文区（划词/OCR 时生效）";
    }

    private void UpdateSourceHelpers()
    {
        bool hasText = !string.IsNullOrEmpty(SourceTextBox.Text);
        SourcePlaceholder.Visibility = hasText ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        ClearSourceButton.Visibility = hasText ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    }

    private void UpdateOutputVisibility(bool forceVisible = false)
    {
        bool shouldShow = forceVisible
            || _ocrPendingActive
            || !string.IsNullOrWhiteSpace(SourceTextBox.Text)
            || !string.IsNullOrEmpty(OutputTextBox.Text);

        OutputSection.Visibility = shouldShow ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    }

    private void SwapLanguagesButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        VeloTrans.Core.Language src = SelectedLanguage(SourceBox);
        VeloTrans.Core.Language dst = SelectedLanguage(TargetBox);

        if (src == VeloTrans.Core.Language.Auto && dst == VeloTrans.Core.Language.Auto)
        {
            ShowHint("源语种与目标语种均为自动", isError: false, brushKey: MutedBrush);
            return;
        }

        VeloTrans.Core.Language newSrc = dst;
        VeloTrans.Core.Language newDst = src;

        // 若原为 Auto → 英文，根据当前原文检测实际语种，智能互换为 英文 → 中文（或日文）。
        if (src == VeloTrans.Core.Language.Auto && dst != VeloTrans.Core.Language.Auto && !string.IsNullOrWhiteSpace(SourceTextBox.Text))
        {
            VeloTrans.Core.Language detected = LanguageDetector.Detect(SourceTextBox.Text);
            if (detected != VeloTrans.Core.Language.Auto && detected != dst)
            {
                newDst = detected;
            }
        }

        _suppressLanguageChange = true;
        try
        {
            SelectLanguage(SourceBox, newSrc);
            SelectLanguage(TargetBox, newDst);
        }
        finally
        {
            _suppressLanguageChange = false;
        }

        _session.SetLanguages(newSrc, newDst);
    }

    private static void SelectLanguage(WpfControls.ComboBox box, Language language)
    {
        for (int i = 0; i < LanguageOption.All.Count; i++)
        {
            if (LanguageOption.All[i].Value == language)
            {
                box.SelectedIndex = i;
                return;
            }
        }

        box.SelectedIndex = 0;
    }

    private void ClearSourceButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        StopSpeaking();
        ResetMergeState();
        ResetManualBoxHeights();
        SourceTextBox.Clear();
        OutputTextBox.Clear();
        UpdateOutputVisibility();
        SourceTextBox.Focus();
    }

    private void ResizeThumb_DragStarted(object sender, WpfPrimitives.DragStartedEventArgs e)
    {
        _isResizing = AppNative.TryGetCursorPos(out _dragStartCursorX, out _dragStartCursorY);
        Wpf.DpiScale dpi = WpfMedia.VisualTreeHelper.GetDpi(this);
        _dragStartDpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        _dragStartDpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        _dragStartWidth = ActualWidth > 0 ? ActualWidth : Width;
        _dragStartOutputHeight = OutputTextBox.ActualHeight > 0 ? OutputTextBox.ActualHeight : OutputTextBox.MinHeight;
        _dragStartSourceHeight = SourceTextBox.ActualHeight > 0 ? SourceTextBox.ActualHeight : SourceTextBox.MinHeight;
    }

    private bool TryGetDragDeltaDip(out double dx, out double dy)
    {
        if (!_isResizing || !AppNative.TryGetCursorPos(out int cx, out int cy))
        {
            dx = 0;
            dy = 0;
            return false;
        }

        dx = (cx - _dragStartCursorX) / _dragStartDpiX;
        dy = (cy - _dragStartCursorY) / _dragStartDpiY;
        return true;
    }

    private void RightResizeThumb_DragDelta(object sender, WpfPrimitives.DragDeltaEventArgs e)
    {
        if (TryGetDragDeltaDip(out double dx, out _))
        {
            Width = ClampWidth(_dragStartWidth + dx);
        }
    }

    private void BottomResizeThumb_DragDelta(object sender, WpfPrimitives.DragDeltaEventArgs e)
    {
        if (TryGetDragDeltaDip(out _, out double dy))
        {
            ApplyVerticalResize(dy);
        }
    }

    private void CornerResizeThumb_DragDelta(object sender, WpfPrimitives.DragDeltaEventArgs e)
    {
        if (TryGetDragDeltaDip(out double dx, out double dy))
        {
            Width = ClampWidth(_dragStartWidth + dx);
            ApplyVerticalResize(dy);
        }
    }

    private void ApplyVerticalResize(double dy)
    {
        if (OutputSection.Visibility == Wpf.Visibility.Visible)
        {
            double targetH = Math.Clamp(_dragStartOutputHeight + dy, 56, MaxOutputMaxHeight);
            OutputTextBox.Height = targetH;
            OutputTextBox.MaxHeight = ClampOutputMaxHeight(Math.Max(targetH, MinOutputMaxHeight));
        }
        else
        {
            double targetSrcH = Math.Clamp(_dragStartSourceHeight + dy, 56, 360);
            SourceTextBox.Height = targetSrcH;
            SourceTextBox.MaxHeight = Math.Max(150, targetSrcH);
        }
    }

    private void ResizeThumb_DragCompleted(object sender, WpfPrimitives.DragCompletedEventArgs e)
    {
        _isResizing = false;
        SizePreferenceChanged?.Invoke(Math.Round(Width), Math.Round(OutputTextBox.MaxHeight));
    }

    private void CornerResizeThumb_MouseDoubleClick(object sender, WpfInput.MouseButtonEventArgs e)
    {
        ResetManualBoxHeights();
    }

    private void ResetManualBoxHeights()
    {
        OutputTextBox.ClearValue(Wpf.FrameworkElement.HeightProperty);
        SourceTextBox.ClearValue(Wpf.FrameworkElement.HeightProperty);
        SourceTextBox.MaxHeight = 150;
    }

    private static double ClampWidth(double width)
        => double.IsFinite(width) ? Math.Clamp(width, MinPopupWidth, MaxPopupWidth) : 480;

    private static double ClampOutputMaxHeight(double height)
        => double.IsFinite(height) ? Math.Clamp(height, MinOutputMaxHeight, MaxOutputMaxHeight) : 280;

    private void SourceTextBox_TextChanged(object sender, WpfControls.TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        if (!_applyingMerge)
        {
            ResetMergeState();
        }

        UpdateSourceHelpers();
        UpdateSourceCollapseVisual();
        UpdateOutputVisibility();
        _session.SetText(SourceTextBox.Text);
    }

    private void SourceTextBox_PreviewKeyDown(object sender, WpfInput.KeyEventArgs e)
    {
        if (e.Key != WpfInput.Key.Return || e.IsRepeat)
        {
            return;
        }

        if (WpfInput.Keyboard.IsKeyDown(WpfInput.Key.ImeProcessed))
        {
            return;
        }

        if ((WpfInput.Keyboard.Modifiers & WpfInput.ModifierKeys.Shift) != 0)
        {
            return;
        }

        e.Handled = true;
        _session.RetranslateNow();
    }

    private void OnWindowPreviewKeyDown(object sender, WpfInput.KeyEventArgs e)
    {
        if (e.Key == WpfInput.Key.Escape)
        {
            e.Handled = true;
            HideCard();
        }
    }

    private void LanguageBox_SelectionChanged(object sender, WpfControls.SelectionChangedEventArgs e)
    {
        if (_ready && !_suppressLanguageChange)
        {
            _session.SetLanguages(SelectedLanguage(SourceBox), SelectedLanguage(TargetBox));
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e) => _dismissTracker.Reset();

    private void CopySourceButton_Click(object sender, Wpf.RoutedEventArgs e)
        => CopyToClipboard(SourceTextBox.Text, isSource: true);

    private void CopyOutputButton_Click(object sender, Wpf.RoutedEventArgs e)
        => CopyToClipboard(OutputTextBox.Text, isSource: false);

    private void TranslateButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SourceTextBox.Text))
        {
            ShowHint("请先输入要翻译的文本", isError: false, brushKey: MutedBrush);
            SourceTextBox.Focus();
            return;
        }

        _session.RetranslateNow();
    }

    private void VolumeButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        VolumePopup.IsOpen = !VolumePopup.IsOpen;
    }

    private void VolumeSlider_ValueChanged(object sender, Wpf.RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressVolumeChange)
        {
            return;
        }

        int percent = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        _ttsVolume = percent / 100.0;
        UpdateVolumeVisual(percent);
        TtsVolumeChanged?.Invoke(_ttsVolume);
    }

    private void VolumePopup_Closed(object? sender, EventArgs e)
    {
        if (_ready && !_detached)
        {
            TtsVolumeCommitted?.Invoke(_ttsVolume);
        }
    }

    private void SpeakSourceButton_Click(object sender, Wpf.RoutedEventArgs e)
        => ToggleSpeak(SpeakSide.Source, SourceTextBox.Text, SelectedLanguage(SourceBox));

    private void SpeakOutputButton_Click(object sender, Wpf.RoutedEventArgs e)
        => ToggleSpeak(SpeakSide.Output, OutputTextBox.Text, SelectedLanguage(TargetBox));

    private void ToggleSpeak(SpeakSide side, string text, Language language)
    {
        if (_tts is null)
        {
            ShowHint("朗读引擎未就绪", isError: true);
            return;
        }

        if (_speakSide == side)
        {
            StopSpeaking();
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowHint("没有可朗读的内容", isError: true);
            return;
        }

        int generation = ++_speakGeneration;
        _speakSide = side;
        UpdateSpeakButtons();

        // 放到后台线程池执行，避免引擎路由、词典正则与 WASAPI PreWarm 阻塞 UI 线程。
        _ = Task.Run(() => SpeakInBackgroundAsync(generation, text, language));
    }

    private async Task SpeakInBackgroundAsync(int generation, string text, Language language)
    {
        try
        {
            await _tts!.SpeakAsync(text, language).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_detached && generation == _speakGeneration)
                {
                    ShowHint($"朗读失败：{ex.Message}", isError: true);
                }
            });
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_detached && generation == _speakGeneration)
                {
                    _speakSide = SpeakSide.None;
                    UpdateSpeakButtons();
                }
            });
        }
    }

    private void StopSpeaking()
    {
        _speakGeneration++;
        bool wasSpeaking = _speakSide != SpeakSide.None;
        _speakSide = SpeakSide.None;
        UpdateSpeakButtons();
        if (wasSpeaking && _tts is not null)
        {
            _ = _tts.StopAsync().ContinueWith(
                static t => Trace.WriteLine($"[VeloTrans] 停止朗读异常（忽略）：{t.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    private static void ResetChipButtonVisual(WpfControls.Button button)
    {
        button.ClearValue(WpfControls.Control.BackgroundProperty);
        button.ClearValue(WpfControls.Control.ForegroundProperty);
    }

    private void UpdateSpeakButtons()
    {
        bool srcSpeaking = _speakSide == SpeakSide.Source;
        SpeakSourceGlyph.Text = srcSpeaking ? "\uE71A" : "\uE767";
        SpeakSourceLabel.Text = srcSpeaking ? "停止" : "朗读";
        if (srcSpeaking)
        {
            SpeakSourceButton.Background = BrushOf(ActiveChipBrush);
            SpeakSourceButton.Foreground = BrushOf(AccentBrush);
        }
        else
        {
            ResetChipButtonVisual(SpeakSourceButton);
        }

        bool outSpeaking = _speakSide == SpeakSide.Output;
        SpeakOutputGlyph.Text = outSpeaking ? "\uE71A" : "\uE767";
        SpeakOutputLabel.Text = outSpeaking ? "停止" : "朗读";
        if (outSpeaking)
        {
            SpeakOutputButton.Background = BrushOf(ActiveChipBrush);
            SpeakOutputButton.Foreground = BrushOf(AccentBrush);
        }
        else
        {
            ResetChipButtonVisual(SpeakOutputButton);
        }
    }

    private void UpdateCopyButtonsForTheme()
    {
        if (_copySourceFlashTimer.IsEnabled)
        {
            CopySourceButton.Background = BrushOf(SuccessChipBrush);
            CopySourceButton.Foreground = BrushOf(GpuBrush);
        }
        else
        {
            ResetChipButtonVisual(CopySourceButton);
        }

        if (_copyOutputFlashTimer.IsEnabled)
        {
            CopyOutputButton.Background = BrushOf(SuccessChipBrush);
            CopyOutputButton.Foreground = BrushOf(GpuBrush);
        }
        else
        {
            ResetChipButtonVisual(CopyOutputButton);
        }
    }

    private void CopyToClipboard(string text, bool isSource)
    {
        if (string.IsNullOrEmpty(text))
        {
            ShowHint("没有可复制的内容", isError: true);
            return;
        }

        try
        {
            Wpf.Clipboard.SetText(text);
            if (isSource)
            {
                CopySourceGlyph.Text = "\uE73E";
                CopySourceLabel.Text = "已复制";
                CopySourceButton.Background = BrushOf(SuccessChipBrush);
                CopySourceButton.Foreground = BrushOf(GpuBrush);
                _copySourceFlashTimer.Stop();
                _copySourceFlashTimer.Start();
            }
            else
            {
                CopyOutputGlyph.Text = "\uE73E";
                CopyOutputLabel.Text = "已复制";
                CopyOutputButton.Background = BrushOf(SuccessChipBrush);
                CopyOutputButton.Foreground = BrushOf(GpuBrush);
                _copyOutputFlashTimer.Stop();
                _copyOutputFlashTimer.Start();
            }
        }
        catch (Exception ex)
        {
            ShowHint($"复制失败：{ex.Message}", isError: true);
        }
    }

    private void OnCopySourceFlashTick(object? sender, EventArgs e)
    {
        _copySourceFlashTimer.Stop();
        CopySourceGlyph.Text = "\uE8C8";
        CopySourceLabel.Text = "复制";
        ResetChipButtonVisual(CopySourceButton);
    }

    private void OnCopyOutputFlashTick(object? sender, EventArgs e)
    {
        _copyOutputFlashTimer.Stop();
        CopyOutputGlyph.Text = "\uE8C8";
        CopyOutputLabel.Text = "复制译文";
        ResetChipButtonVisual(CopyOutputButton);
    }

    private void MergeLinesButton_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (_rawBeforeMerge is not null)
        {
            string original = _rawBeforeMerge;
            ResetMergeState();
            ApplySourceTextProgrammatically(original);
            ShowHint("已恢复原换行", isError: false);
            _session.RetranslateNow();
            return;
        }

        string current = SourceTextBox.Text;
        if (string.IsNullOrWhiteSpace(current))
        {
            ShowHint("没有可合并的内容", isError: true);
            return;
        }

        string merged = TextLineMerger.MergePlainText(current);
        if (string.Equals(merged, current, StringComparison.Ordinal))
        {
            ShowHint("无需合并换行", isError: false, brushKey: MutedBrush);
            return;
        }

        _rawBeforeMerge = current;
        UpdateMergeButtonStyle();
        ApplySourceTextProgrammatically(merged);
        ShowHint("已合并换行", isError: false);
        _session.RetranslateNow();
    }

    private void UpdateMergeButtonStyle()
    {
        bool merged = _rawBeforeMerge is not null;
        MergeLinesLabel.Text = merged ? "恢复换行" : "合并换行";
        if (merged)
        {
            MergeLinesButton.Background = BrushOf(ActiveChipBrush);
            MergeLinesButton.Foreground = BrushOf(AccentBrush);
        }
        else
        {
            ResetChipButtonVisual(MergeLinesButton);
        }
    }

    private void ApplySourceTextProgrammatically(string text)
    {
        _applyingMerge = true;
        try
        {
            SourceTextBox.Text = text;
        }
        finally
        {
            _applyingMerge = false;
        }
    }

    private void ResetMergeState()
    {
        _rawBeforeMerge = null;
        UpdateMergeButtonStyle();
    }

    private void ShowHint(string text, bool isError, string? brushKey = null)
    {
        HintText.Text = text;
        _hintBrushKey = isError ? ErrorBrush : brushKey ?? GpuBrush;
        HintText.Foreground = BrushOf(_hintBrushKey);
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    private void OnHintTimerTick(object? sender, EventArgs e)
    {
        _hintTimer.Stop();
        HintText.Text = string.Empty;
    }

    // ------------------------------------------------------------------ 显隐与焦点

    private static VeloTrans.Core.Language SelectedLanguage(WpfControls.ComboBox box)
        => (box.SelectedItem as LanguageOption)?.Value ?? VeloTrans.Core.Language.Auto;

    private void OnFocusTimerTick(object? sender, EventArgs e)
    {
        if (_detached || !IsVisible || _sourceCollapsedNow)
        {
            _focusTimer.Stop();
            return;
        }

        if (AppNative.AreModifiersDown() && _focusTicks++ < FocusPollMaxTicks)
        {
            return;
        }

        _focusTimer.Stop();
        if (IsActive)
        {
            SourceTextBox.Focus();
            WpfInput.Keyboard.Focus(SourceTextBox);
            SourceTextBox.SelectAll();
        }
    }

    private void RestoreSavedPosition()
    {
        if (!_hasSavedPosition)
        {
            WindowStartupLocation = Wpf.WindowStartupLocation.CenterScreen;
            return;
        }

        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : 220;
        double left = Wpf.SystemParameters.VirtualScreenLeft;
        double top = Wpf.SystemParameters.VirtualScreenTop;
        double right = left + Wpf.SystemParameters.VirtualScreenWidth;
        double bottom = top + Wpf.SystemParameters.VirtualScreenHeight;

        WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
        Left = Math.Clamp(_savedLeft, left, Math.Max(left, right - width));
        Top = Math.Clamp(_savedTop, top, Math.Max(top, bottom - Math.Min(height, 160)));
    }

    // ------------------------------------------------------------------ 状态呈现

    private void OnEngineStatusChanged(object? sender, EngineStatusSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() => ApplyEngineStatus(snapshot), DispatcherPriority.Normal);
    }

    private void ApplyEngineStatus(EngineStatusSnapshot snapshot)
    {
        if (_detached)
        {
            return;
        }

        _engineStatus = snapshot;
        (string Text, string Brush) pill = snapshot.State switch
        {
            EngineState.Starting => ("启动中", WarnBrush),
            EngineState.WarmGpu => ("GPU", GpuBrush),
            EngineState.WarmCpu => ("CPU", CpuBrush),
            _ => ("待机", MutedBrush),
        };
        StatusText.Text = pill.Text;
        StatusText.Foreground = BrushOf(pill.Brush);
        StatusDot.Fill = BrushOf(pill.Brush);
        StatusPill.ToolTip = string.IsNullOrEmpty(snapshot.LastError)
            ? "翻译引擎状态"
            : $"翻译引擎状态{Environment.NewLine}{snapshot.LastError}";

        RenderTranslateStatus();
    }

    private void OnSessionStateChanged(TranslateSessionState state)
    {
        _sessionEvents.Enqueue(new SessionUiEvent(state, null));
        ScheduleSessionFlush();
    }

    private void ApplySessionState(TranslateSessionState state)
    {
        if (_detached)
        {
            return;
        }

        _sessionState = state;
        if (state.Phase == TranslatePhase.Running)
        {
            OutputTextBox.Clear();
            UpdateOutputVisibility(forceVisible: true);
        }

        RenderTranslateStatus();
    }

    private void OnSessionDelta(string delta)
    {
        _sessionEvents.Enqueue(new SessionUiEvent(null, delta));
        ScheduleSessionFlush();
    }

    private void ScheduleSessionFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(FlushSessionEvents, DispatcherPriority.Render);
    }

    private void FlushSessionEvents()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        if (_detached)
        {
            while (_sessionEvents.TryDequeue(out _))
            {
            }

            return;
        }

        StringBuilder? batch = null;
        while (_sessionEvents.TryDequeue(out SessionUiEvent item))
        {
            if (item.State is { } state)
            {
                if (batch is { Length: > 0 })
                {
                    AppendOutputBatch(batch.ToString());
                    batch.Clear();
                }

                ApplySessionState(state);
            }
            else if (!string.IsNullOrEmpty(item.Delta))
            {
                batch ??= new StringBuilder();
                batch.Append(item.Delta);
            }
        }

        if (batch is { Length: > 0 })
        {
            AppendOutputBatch(batch.ToString());
        }

        // 处理竞态：清标志位后若刚好又有新事件入队，立即再排一次刷新。
        if (!_sessionEvents.IsEmpty)
        {
            ScheduleSessionFlush();
        }
    }

    private void AppendOutputBatch(string chunk)
    {
        if (OutputSection.Visibility != Wpf.Visibility.Visible)
        {
            OutputSection.Visibility = Wpf.Visibility.Visible;
        }

        OutputTextBox.AppendText(chunk);
        if (OutputTextBox.SelectionLength == 0)
        {
            OutputTextBox.ScrollToEnd();
        }
    }

    private void RenderTranslateStatus()
    {
        if (_sessionState is null)
        {
            TranslateStatusText.Text = string.Empty;
            return;
        }

        TranslateSessionState state = _sessionState;
        string text;
        string brush = MutedBrush;
        switch (state.Phase)
        {
            case TranslatePhase.Idle:
            case TranslatePhase.Cancelled:
                text = string.Empty;
                break;
            case TranslatePhase.Pending:
                text = "…";
                break;
            case TranslatePhase.Running:
                bool cold = _engineStatus.State is EngineState.Stopped or EngineState.Starting;
                text = cold ? "启动中…" : "流式输出中…";
                break;
            case TranslatePhase.Completed:
                text = state.Message ?? "完成";
                brush = GpuBrush;
                break;
            case TranslatePhase.Failed:
                text = string.IsNullOrEmpty(state.Message) ? "翻译失败" : $"错误：{state.Message}";
                brush = ErrorBrush;
                break;
            case TranslatePhase.Invalid:
                text = state.Message ?? "无法翻译";
                brush = WarnBrush;
                break;
            default:
                text = string.Empty;
                break;
        }

        TranslateStatusText.Text = text;
        TranslateStatusText.Foreground = BrushOf(brush);
        TranslateStatusText.ToolTip = text;
    }

    private WpfMedia.Brush BrushOf(string key)
    {
        if (TryFindResource(key) is WpfMedia.Brush brush)
        {
            return brush;
        }

        return (WpfMedia.Brush)Wpf.SystemColors.ControlTextBrush.GetAsFrozen();
    }
}
