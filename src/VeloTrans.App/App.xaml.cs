using System.Diagnostics;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Engine.Llm;
using VeloTrans.Win32;
using Wpf = System.Windows;

namespace VeloTrans.App;

/// <summary>
/// 托盘常驻入口：单实例保护、配置加载、LLM 引擎与全局热键的装配、浮窗预热，以及保证不留
/// <c>llama-server.exe</c> 残留的有序退出。
/// </summary>
public partial class App : Wpf.Application
{
    private const string InstanceMutexName = @"Local\VeloTrans.App.Instance";
    private const string ShowSignalName = @"Local\VeloTrans.App.ShowSignal";
    private const string InputPopupHotkeyId = "InputPopup";
    private const string SelectionTranslateHotkeyId = "SelectionTranslate";
    private const string NoSelectionHint = "未获取到选中文本，可直接输入";

    /// <summary>退出时等待引擎结束子进程的最长时间；超时后由 JobObject KILL_ON_JOB_CLOSE 兜底。</summary>
    private static readonly TimeSpan EngineShutdownTimeout = TimeSpan.FromSeconds(5);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showSignalRegistration;
    private ConfigService? _configService;
    private AppConfig _config = AppConfig.CreateDefault();
    private ILlmEngine? _engine;
    private GlobalHotkeyManager? _hotkeys;
    private TrayController? _tray;
    private TranslateWindow? _window;
    private ThemeManager? _theme;
    private bool _exiting;
    private int _selectionBusy;

    protected override void OnStartup(Wpf.StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // 已有实例在运行：让它呼出翻译窗口，本进程直接退出。
            ActivateExistingInstance();
            Shutdown();
            return;
        }

        try
        {
            InitializeCore();
        }
        catch (Exception ex)
        {
            ReportFatal("VeloTrans 启动失败", ex);
            ExitApplication();
        }
    }

    protected override void OnExit(Wpf.ExitEventArgs e)
    {
        base.OnExit(e);

        DisposeQuietly(_theme, "ThemeManager");
        _theme = null;

        _showSignalRegistration?.Unregister(null);
        _showSignalRegistration = null;
        _showSignal?.Dispose();
        _showSignal = null;

        try
        {
            _instanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 当前线程并不持有互斥体（启动早期即退出的路径），无需释放。
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    /// <summary>
    /// 有序退出：注销热键 → 隐藏并释放托盘 → 浮窗收尾 → 等待引擎结束子进程（≤ 5 秒）→ Shutdown。
    /// 供托盘菜单「退出」调用；可重复调用。
    /// </summary>
    public void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;

        // 1. 注销全局热键（先停掉可能唤起窗口的入口）
        DisposeQuietly(_hotkeys, "GlobalHotkeyManager");
        _hotkeys = null;

        // 2. 隐藏并释放托盘图标
        DisposeQuietly(_tray, "NotifyIcon");
        _tray = null;

        // 3. 浮窗：解除订阅、取消进行中的翻译流、隐藏
        try
        {
            _window?.PrepareForExit();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 浮窗收尾异常（忽略）：{ex.Message}");
        }

        // 4. 结束 llama-server.exe 子进程并归还显存
        if (_engine is not null)
        {
            try
            {
                Task disposeTask = _engine.DisposeAsync().AsTask();
                if (!disposeTask.Wait(EngineShutdownTimeout))
                {
                    Trace.WriteLine("[VeloTrans] 等待引擎释放超时，由 JobObject KILL_ON_JOB_CLOSE 在进程退出时兜底清理。");
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 引擎释放异常（忽略）：{ex.Message}");
            }

            _engine = null;
        }

        Shutdown();
    }

    // ------------------------------------------------------------------ 启动

    private void InitializeCore()
    {
        string? configWarning;
        (_config, _configService, configWarning) = LoadConfiguration();

        // 主题先于任何窗口应用：窗口与托盘菜单都以 DynamicResource 引用色板。
        _theme = new ThemeManager(_config.Ui.Theme);
        _theme.Apply();
        _theme.StartSystemTracking();

        _engine = new LlamaServerManager(_config);
        _window = new TranslateWindow(_engine, pinned: _config.Ui.AlwaysOnTop);
        _window.AttachTheme(_theme);

        _tray = new TrayController(_window, _config.Llm.DeviceMode);
        _tray.OpenWindowRequested += ShowWindow;
        _tray.DeviceModeRequested += OnDeviceModeRequested;
        _tray.ReleaseRequested += OnReleaseRequested;
        _tray.ExitRequested += ExitApplication;

        // 单实例：后续启动的进程通过这个事件请求本实例呼出窗口。
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _showSignalRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showSignal,
            (_, _) => Dispatcher.BeginInvoke(new Action(ShowWindow)),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        RegisterGlobalHotkeys();

        if (configWarning is not null)
        {
            _tray.ShowBalloon("VeloTrans", configWarning);
        }

        // 预热隐藏浮窗：首次呼出时窗口句柄与视觉树均已就绪。
        _window.Prewarm();
    }

    private (AppConfig Config, ConfigService? Service, string? Warning) LoadConfiguration()
    {
        try
        {
            ConfigService service = ConfigService.Load();
            return (service.Config, service, null);
        }
        catch (Exception ex)
        {
            // config.json 损坏等情况不应让程序无法启动：退回默认配置（不落盘，避免覆盖用户文件）。
            Trace.WriteLine($"[VeloTrans] 配置加载失败，使用默认配置：{ex.Message}");
            return (AppConfig.CreateDefault(), null, $"配置加载失败，已临时使用默认配置：{ex.Message}");
        }
    }

    /// <summary>注册输入弹窗与划词翻译两个热键。热键冲突不是致命问题：仍可从托盘打开窗口。</summary>
    private void RegisterGlobalHotkeys()
    {
        string inputPopupText = string.IsNullOrWhiteSpace(_config.Hotkeys.InputPopup)
            ? "Alt+Space"
            : _config.Hotkeys.InputPopup;
        string selectionText = string.IsNullOrWhiteSpace(_config.Hotkeys.SelectionTranslate)
            ? "Alt+D"
            : _config.Hotkeys.SelectionTranslate;

        try
        {
            var hotkeys = new GlobalHotkeyManager();
            _hotkeys = hotkeys;
            hotkeys.CallbackError += OnHotkeyCallbackError;

            if (!hotkeys.TryRegister(InputPopupHotkeyId, inputPopupText, ShowWindow, out string? error))
            {
                ReportHotkeyFailure(inputPopupText, error);
            }

            if (!hotkeys.TryRegister(SelectionTranslateHotkeyId, selectionText, CaptureSelection, out error))
            {
                ReportHotkeyFailure(selectionText, error);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 全局热键初始化失败：{ex.Message}");
            ReportHotkeyFailure(inputPopupText, ex.Message);
        }
    }

    private void ReportHotkeyFailure(string hotkeyText, string? error)
        => _tray?.ShowBalloon(
            "VeloTrans",
            $"全局热键 {hotkeyText} 注册失败：{error}。可双击托盘图标或右键菜单打开翻译窗口。");

    private static void ActivateExistingInstance()
    {
        try
        {
            using EventWaitHandle signal = EventWaitHandle.OpenExisting(ShowSignalName);
            _ = signal.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // 先启动的实例尚未创建信号（或正在退出），忽略。
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 通知已运行实例失败：{ex.Message}");
        }
    }

    // ------------------------------------------------------------------ 托盘 / 热键动作

    private void ShowWindow()
    {
        if (!_exiting)
        {
            _window?.ShowForInput();
        }
    }

    /// <summary>
    /// 划词翻译热键（UI 线程）：取词全程异步，不卡消息泵。取到文本则在光标旁弹出并立即翻译；
    /// 没取到（空选区、目标不响应 Ctrl+C、取词出错）则退回输入弹窗并温和提示。
    /// </summary>
    private void CaptureSelection()
    {
        if (_exiting || Interlocked.Exchange(ref _selectionBusy, 1) != 0)
        {
            return;
        }

        RunSafely(CaptureSelectionAsync(), "划词取词");
    }

    private async Task CaptureSelectionAsync()
    {
        try
        {
            SelectionCaptureResult result = await SelectionCapturer.CaptureSelectionAsync().ConfigureAwait(true);
            if (_exiting || _window is null)
            {
                return;
            }

            if (result.HasText)
            {
                _window.ShowForSelection(result.Text!, result.Position.Cursor.X, result.Position.Cursor.Y, result.Position.WorkArea);
            }
            else
            {
                _window.ShowForInput(NoSelectionHint);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[VeloTrans] 划词取词失败：{ex}");
            if (!_exiting && _window is not null)
            {
                _window.ShowForInput(NoSelectionHint);
            }
        }
        finally
        {
            Volatile.Write(ref _selectionBusy, 0);
        }
    }

    private void OnDeviceModeRequested(DeviceMode mode)
    {
        RunSafely(ApplyDeviceModeAsync(mode), $"切换设备模式（{mode}）");
    }

    private async Task ApplyDeviceModeAsync(DeviceMode mode)
    {
        await _engine!.SetDeviceModeAsync(mode).ConfigureAwait(false);
        _configService?.Save();
        await Dispatcher.InvokeAsync(() => _tray?.SetDeviceMode(mode));
    }

    private void OnReleaseRequested()
    {
        RunSafely(_engine!.ReleaseAsync(), "释放显存 / 模型");
    }

    private void OnHotkeyCallbackError(string id, Exception exception)
    {
        Trace.WriteLine($"[VeloTrans] 热键 {id} 回调异常：{exception.Message}");
    }

    /// <summary>执行一个不阻塞界面的任务，失败时经托盘气泡提示，绝不抛出未观察异常。</summary>
    private void RunSafely(Task task, string what)
    {
        _ = task.ContinueWith(
            t =>
            {
                Exception? error = t.Exception?.GetBaseException();
                if (error is null || error is OperationCanceledException || _exiting)
                {
                    return;
                }

                Trace.WriteLine($"[VeloTrans] {what}失败：{error}");
                Dispatcher.BeginInvoke(new Action(() => _tray?.ShowBalloon("VeloTrans", $"{what}失败：{error.Message}")));
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ 异常兜底

    private void OnDispatcherUnhandledException(
        object sender,
        Wpf.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        Trace.WriteLine($"[VeloTrans] UI 线程未处理异常：{e.Exception}");
        e.Handled = true;

        if (_exiting)
        {
            return;
        }

        if (_tray is { IsDisposed: false } tray)
        {
            tray.ShowBalloon(
                "VeloTrans",
                $"发生内部错误：{e.Exception.Message}",
                System.Windows.Forms.ToolTipIcon.Error);
        }
        else
        {
            ReportFatal("VeloTrans 发生内部错误", e.Exception);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Trace.WriteLine($"[VeloTrans] 未观察的任务异常：{e.Exception.GetBaseException()}");
        e.SetObserved();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Trace.WriteLine($"[VeloTrans] 后台线程未处理异常：{e.ExceptionObject}");
    }

    private static void ReportFatal(string title, Exception exception)
    {
        try
        {
            Wpf.MessageBox.Show(
                $"{title}{Environment.NewLine}{Environment.NewLine}{exception.Message}",
                "VeloTrans",
                Wpf.MessageBoxButton.OK,
                Wpf.MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 错误提示失败：{ex.Message}");
        }
    }

    private static void DisposeQuietly(IDisposable? resource, string name)
    {
        if (resource is null)
        {
            return;
        }

        try
        {
            resource.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 释放 {name} 异常（忽略）：{ex.Message}");
        }
    }
}
