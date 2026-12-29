using System.Diagnostics;
using System.Text;
using System.Windows.Threading;
using VeloTrans.App.Translation;
using VeloTrans.Engine.Ocr;
using VeloTrans.Win32;
using VeloTrans.Core;
using VeloTrans.Core.Engines;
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
/// 极简单卡片翻译浮窗。常驻隐藏，呼出时只做显示与聚焦（首次呼出前已预热）。
/// 翻译逻辑全部在 <see cref="TranslateSession"/>，本类只负责界面、焦点与显隐。
/// </summary>
public partial class TranslateWindow : Wpf.Window
{
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan HintDuration = TimeSpan.FromMilliseconds(1400);
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(16);
    private const int FocusPollMaxTicks = 25; // 约 400ms：等待 Alt 等修饰键抬起再聚焦输入框

    // 代码里直接设置的画刷一律按资源键取（应用级主题色板），不缓存实例，主题切换后自然更新。
    private const string MutedBrush = "MutedBrush";
    private const string GpuBrush = "GpuBrush";
    private const string CpuBrush = "CpuBrush";
    private const string WarnBrush = "WarnBrush";
    private const string ErrorBrush = "ErrorBrush";

    private readonly ILlmEngine _engine;
    private readonly ITtsEngine? _tts;
    private readonly TranslateSession _session;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _hintTimer;
    private readonly StringBuilder _pendingOutput = new();

    private enum SpeakSide { None, Source, Output }
    private SpeakSide _speakSide;
    private int _speakGeneration;

    private string? _rawBeforeMerge;
    private bool _applyingMerge;
    private bool _ocrPendingActive;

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

    public TranslateWindow(ILlmEngine engine, bool pinned = false, ITtsEngine? tts = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _tts = tts;
        _session = new TranslateSession(engine);

        InitializeComponent();

        SourceBox.ItemsSource = LanguageOption.All;
        TargetBox.ItemsSource = LanguageOption.All;
        SourceBox.SelectedIndex = 0;
        TargetBox.SelectedIndex = 0;
        PinButton.IsChecked = pinned;
        UpdatePinGlyph();

        _hideTimer = new DispatcherTimer(HideDelay, DispatcherPriority.Background, OnHideTimerTick, Dispatcher);
        _focusTimer = new DispatcherTimer(FocusPollInterval, DispatcherPriority.Input, OnFocusTimerTick, Dispatcher);
        _hintTimer = new DispatcherTimer(HintDuration, DispatcherPriority.Background, OnHintTimerTick, Dispatcher);

        Activated += OnWindowActivated;
        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        SourceBox.DropDownClosed += OnLanguageDropDownClosed;
        TargetBox.DropDownClosed += OnLanguageDropDownClosed;

        _session.DeltaReceived += OnSessionDelta;
        _session.StateChanged += OnSessionStateChanged;
        _engine.StatusChanged += OnEngineStatusChanged;

        _ready = true;
        ApplyEngineStatus(_engine.CurrentStatus);
    }

    /// <summary>请求打开设置窗（顶栏齿轮按钮）。</summary>
    public event Action? SettingsRequested;

    /// <summary>是否置顶。置顶时不因失焦隐藏。</summary>
    public bool IsPinned => PinButton.IsChecked == true;

    /// <summary>从外部设置置顶状态（设置窗保存后调用）；触发与手动点击相同的状态处理。</summary>
    public void SetPinned(bool pinned) => PinButton.IsChecked = pinned;

    /// <summary>跟随主题管理器：主题切换后重新着色代码里直接设置的前景色。可重复调用。</summary>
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
    }

    private void OnThemeChanged()
    {
        if (_detached)
        {
            return;
        }

        if (_hintBrushKey is not null && HintText.Text.Length > 0)
        {
            HintText.Foreground = BrushOf(_hintBrushKey);
        }

        ApplyEngineStatus(_engineStatus);
    }

    /// <summary>预热：透明、不激活地显示一次再隐藏，让窗口句柄、视觉树与渲染在首次呼出前就绪。</summary>
    public void Prewarm()
    {
        if (_detached || IsVisible)
        {
            return;
        }

        try
        {
            Opacity = 0;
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
            Opacity = 1;
            ShowActivated = true;
        }
    }

    /// <summary>呼出：显示窗口、激活，并把焦点交给原文输入框（全选，直接打字即可覆盖）。窗口居中或回到手动拖动过的位置。</summary>
    public void ShowForInput() => ShowCore(hint: null, isError: false, brushKey: null);

    /// <summary>同 <see cref="ShowForInput"/>，并在提示条温和显示一条说明（如未取到选中文本）。</summary>
    public void ShowForInput(string hint)
    {
        ArgumentNullException.ThrowIfNull(hint);
        ShowCore(hint, isError: false, brushKey: MutedBrush);
    }

    /// <summary>
    /// 划词翻译：填入取到的选中文本，把浮窗放到光标旁（不越出工作区，放不下时翻到另一侧或钳制到边界），
    /// 立即开始翻译（跳过防抖）。不影响「居中或记住手动拖动位置」的输入弹窗定位。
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
        StopSpeaking();
        ResetMergeState();
        _session.Cancel();
        OutputTextBox.Clear();
        SourceTextBox.Text = text; // TextChanged → 会话启动防抖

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
        StopSpeaking();
        ResetMergeState();
        _session.Cancel();
        SourceTextBox.Clear();
        OutputTextBox.Clear();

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
            // 用户在识别过程中主动关闭 / 取消了卡片，不打扰用户。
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

            // 先按当前窗口 DPI 写入估算 Left/Top，避免 Show() 首帧在错误屏幕闪烁；随后用 SetWindowPos 精确落位。
            Wpf.DpiScale currentDpi = WpfMedia.VisualTreeHelper.GetDpi(this);
            WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
            Left = leftPx / (currentDpi.DpiScaleX > 0 ? currentDpi.DpiScaleX : 1.0);
            Top = topPx / (currentDpi.DpiScaleY > 0 ? currentDpi.DpiScaleY : 1.0);

            ShowCore(hint, isError, brushKey, restoreSavedPosition: false);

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
        ShowCore(hint, isError, brushKey, restoreSavedPosition: false);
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

    /// <summary>浮窗显示后的高度：按固定宽度测量内容（SizeToContent=Height，此时窗口可能尚未显示）。</summary>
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

        return ActualHeight > 0 ? ActualHeight : 320;
    }

    private void ShowCore(string? hint, bool isError, string? brushKey, bool restoreSavedPosition = true)
    {
        if (_detached)
        {
            return;
        }

        if (!IsVisible)
        {
            try
            {
                if (restoreSavedPosition)
                {
                    RestoreSavedPosition();
                }

                Show();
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

        // 先借 Topmost 抢到前台；未置顶时稍后回落（激活期间的窗口仍位于普通窗口之上）。
        _hideTimer.Stop();
        Topmost = true;
        Activate();
        if (!IsActive)
        {
            AppNative.SetForeground(new Wpf.Interop.WindowInteropHelper(this).Handle);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(ReleaseTopmostIfNotPinned));
        _focusTicks = 0;
        _focusTimer.Start();
    }

    /// <summary>隐藏窗口并取消进行中的翻译流与朗读（Esc / 关闭按钮 / 失焦）。</summary>
    public void HideCard()
    {
        _ocrPendingActive = false;
        _focusTimer.Stop();
        _hideTimer.Stop();
        StopSpeaking();
        _session.Cancel();
        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>退出前调用：解除订阅、取消请求与朗读、隐藏。此后窗口不再可用。</summary>
    public void PrepareForExit()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        _focusTimer.Stop();
        _hideTimer.Stop();
        _hintTimer.Stop();
        StopSpeaking();
        _session.StateChanged -= OnSessionStateChanged;
        _session.DeltaReceived -= OnSessionDelta;
        _engine.StatusChanged -= OnEngineStatusChanged;
        _session.Cancel();
        if (IsVisible)
        {
            Hide();
        }
    }

    // ------------------------------------------------------------------ 界面事件

    private void TopBar_MouseLeftButtonDown(object sender, WpfInput.MouseButtonEventArgs e)
    {
        // 点在语种下拉框 / 按钮上时不拖动窗口。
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
            // 鼠标左键已抬起时 DragMove 会抛此异常，忽略即可。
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
        Topmost = IsPinned;
        if (!IsPinned && IsVisible && !IsActive)
        {
            ScheduleHide();
        }
    }

    private void UpdatePinGlyph() => PinGlyph.Text = IsPinned ? "" : "";

    private void ReleaseTopmostIfNotPinned()
    {
        if (!_detached && !IsPinned)
        {
            Topmost = false;
        }
    }

    private void SourceTextBox_TextChanged(object sender, WpfControls.TextChangedEventArgs e)
    {
        if (_ready)
        {
            if (!_applyingMerge)
            {
                ResetMergeState();
            }

            // 300ms 防抖与请求抢占都在 TranslateSession 内完成。
            _session.SetText(SourceTextBox.Text);
        }
    }

    private void SourceTextBox_PreviewKeyDown(object sender, WpfInput.KeyEventArgs e)
    {
        if (e.Key != WpfInput.Key.Return || e.IsRepeat)
        {
            return;
        }

        // IME 组字期间的回车（上屏候选词）交给输入法，不触发翻译。
        if (WpfInput.Keyboard.IsKeyDown(WpfInput.Key.ImeProcessed))
        {
            return;
        }

        if ((WpfInput.Keyboard.Modifiers & WpfInput.ModifierKeys.Shift) != 0)
        {
            return; // Shift+Enter 换行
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
        if (_ready)
        {
            // 切换语种立即重译当前非空原文（跳过防抖）。
            _session.SetLanguages(SelectedLanguage(SourceBox), SelectedLanguage(TargetBox));
        }
    }

    private void OnLanguageDropDownClosed(object? sender, EventArgs e)
    {
        // 下拉框打开期间不隐藏；收起后若窗口仍不在前台，重新评估。
        if (IsVisible && !IsPinned && !IsActive)
        {
            ScheduleHide();
        }
    }

    private static VeloTrans.Core.Language SelectedLanguage(WpfControls.ComboBox box)
        => (box.SelectedItem as LanguageOption)?.Value ?? VeloTrans.Core.Language.Auto;

    private void CopySourceButton_Click(object sender, Wpf.RoutedEventArgs e) => CopyToClipboard(SourceTextBox.Text);

    private void CopyOutputButton_Click(object sender, Wpf.RoutedEventArgs e) => CopyToClipboard(OutputTextBox.Text);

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

        _ = SpeakInBackgroundAsync(generation, text, language);
    }

    private async Task SpeakInBackgroundAsync(int generation, string text, Language language)
    {
        try
        {
            await _tts!.SpeakAsync(text, language).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 主动停止或被新朗读打断：正常忽略。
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

    private void UpdateSpeakButtons()
    {
        SpeakSourceButton.Content = _speakSide == SpeakSide.Source ? "■ 停止" : "朗读";
        SpeakOutputButton.Content = _speakSide == SpeakSide.Output ? "■ 停止" : "朗读";
    }

    private void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            ShowHint("没有可复制的内容", isError: true);
            return;
        }

        try
        {
            Wpf.Clipboard.SetText(text);
            ShowHint("已复制", isError: false);
        }
        catch (Exception ex)
        {
            ShowHint($"复制失败：{ex.Message}", isError: true);
        }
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
        MergeLinesButton.Content = "恢复换行";
        ApplySourceTextProgrammatically(merged);
        ShowHint("已合并换行", isError: false);
        _session.RetranslateNow();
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
        MergeLinesButton.Content = "合并换行";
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

    private void OnWindowActivated(object? sender, EventArgs e) => _hideTimer.Stop();

    private void OnWindowDeactivated(object? sender, EventArgs e) => ScheduleHide();

    private void ScheduleHide()
    {
        // 延迟判断：语种下拉等瞬时焦点变化不会把窗口误关。
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void OnHideTimerTick(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        if (_detached || !IsVisible || IsPinned || IsActive)
        {
            return;
        }

        if (SourceBox.IsDropDownOpen || TargetBox.IsDropDownOpen)
        {
            return; // DropDownClosed 后会再次评估
        }

        HideCard();
    }

    private void OnFocusTimerTick(object? sender, EventArgs e)
    {
        if (_detached || !IsVisible)
        {
            _focusTimer.Stop();
            return;
        }

        // Alt+Space 呼出时 Alt 往往还按着：等修饰键抬起再聚焦，避免首键被当成 Alt 组合键。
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
            // 从未拖动过：保持屏幕居中（划词翻译把它放到光标旁之后也要回到中间）。
            WindowStartupLocation = Wpf.WindowStartupLocation.CenterScreen;
            return;
        }

        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : 320;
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
        Dispatcher.InvokeAsync(() => ApplyEngineStatus(snapshot), DispatcherPriority.Background);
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
        StatusPill.ToolTip = string.IsNullOrEmpty(snapshot.LastError)
            ? "翻译引擎状态"
            : $"翻译引擎状态{Environment.NewLine}{snapshot.LastError}";

        RenderTranslateStatus();
    }

    private void OnSessionStateChanged(TranslateSessionState state)
    {
        Dispatcher.InvokeAsync(() => ApplySessionState(state), DispatcherPriority.Background);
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
            lock (_pendingOutput)
            {
                _pendingOutput.Clear();
            }

            OutputTextBox.Clear();
        }

        RenderTranslateStatus();
    }

    private void OnSessionDelta(string delta)
    {
        lock (_pendingOutput)
        {
            _pendingOutput.Append(delta);
        }

        // 多个片段合并到一帧内一次追加，避免逐 token 刷新布局。
        if (Interlocked.Exchange(ref _flushScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(FlushOutput, DispatcherPriority.Render);
    }

    private void FlushOutput()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        if (_detached)
        {
            lock (_pendingOutput)
            {
                _pendingOutput.Clear();
            }

            return;
        }

        string chunk;
        lock (_pendingOutput)
        {
            chunk = _pendingOutput.ToString();
            _pendingOutput.Clear();
        }

        if (chunk.Length == 0)
        {
            return;
        }

        // AppendText 保留用户的划选；仅在未划选时跟随滚动。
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

    /// <summary>按资源键取主题画刷（应用级色板）。色板尚未合并时退回系统控件色，保证窗口仍可显示。</summary>
    private WpfMedia.Brush BrushOf(string key)
    {
        if (TryFindResource(key) is WpfMedia.Brush brush)
        {
            return brush;
        }

        return (WpfMedia.Brush)Wpf.SystemColors.ControlTextBrush.GetAsFrozen();
    }
}
