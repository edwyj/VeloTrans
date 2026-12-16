using System.Diagnostics;
using System.Text;
using System.Windows.Threading;
using VeloTrans.App.Translation;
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

    private static readonly WpfMedia.SolidColorBrush MutedBrush = Frozen(0xFF, 0x9A, 0xA0, 0xA8);
    private static readonly WpfMedia.SolidColorBrush GpuBrush = Frozen(0xFF, 0x7E, 0xE2, 0xA8);
    private static readonly WpfMedia.SolidColorBrush CpuBrush = Frozen(0xFF, 0x8A, 0xB4, 0xF8);
    private static readonly WpfMedia.SolidColorBrush WarnBrush = Frozen(0xFF, 0xF5, 0xC2, 0x6B);
    private static readonly WpfMedia.SolidColorBrush ErrorBrush = Frozen(0xFF, 0xFF, 0x7B, 0x72);

    private readonly ILlmEngine _engine;
    private readonly TranslateSession _session;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _hintTimer;
    private readonly StringBuilder _pendingOutput = new();

    private EngineStatusSnapshot _engineStatus = EngineStatusSnapshot.Initial;
    private TranslateSessionState? _sessionState;
    private int _flushScheduled;

    private bool _ready;
    private bool _detached;
    private int _focusTicks;
    private bool _hasSavedPosition;
    private double _savedLeft;
    private double _savedTop;

    public TranslateWindow(ILlmEngine engine, bool pinned = false)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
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

    /// <summary>是否置顶。置顶时不因失焦隐藏。</summary>
    public bool IsPinned => PinButton.IsChecked == true;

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

    /// <summary>呼出：显示窗口、激活，并把焦点交给原文输入框（全选，直接打字即可覆盖）。</summary>
    public void ShowForInput()
    {
        if (_detached)
        {
            return;
        }

        if (!IsVisible)
        {
            try
            {
                RestoreSavedPosition();
                Show();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 浮窗显示失败：{ex.Message}");
                return;
            }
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

    /// <summary>隐藏窗口并取消进行中的翻译流（Esc / 关闭按钮 / 失焦）。</summary>
    public void HideCard()
    {
        _focusTimer.Stop();
        _hideTimer.Stop();
        _session.Cancel();
        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>退出前调用：解除订阅、取消请求、隐藏。此后窗口不再可用。</summary>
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

    private void PlaceholderButton_Click(object sender, Wpf.RoutedEventArgs e) => ShowHint("敬请期待", isError: false);

    private void ShowHint(string text, bool isError)
    {
        HintText.Text = text;
        HintText.Foreground = isError ? ErrorBrush : GpuBrush;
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
            return; // 从未拖动过：保持屏幕居中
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
        (string Text, WpfMedia.Brush Brush) pill = snapshot.State switch
        {
            EngineState.Starting => ("启动中", WarnBrush),
            EngineState.WarmGpu => ("GPU", GpuBrush),
            EngineState.WarmCpu => ("CPU", CpuBrush),
            _ => ("待机", MutedBrush),
        };
        StatusText.Text = pill.Text;
        StatusText.Foreground = pill.Brush;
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
        WpfMedia.Brush brush = MutedBrush;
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
        TranslateStatusText.Foreground = brush;
        TranslateStatusText.ToolTip = text;
    }

    private static WpfMedia.SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new WpfMedia.SolidColorBrush(WpfMedia.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
