using System.Diagnostics;
using VeloTrans.App.Runtime;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Engine.Llm;
using VeloTrans.Engine.Ocr;
using VeloTrans.Engine.Tts;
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
    private const string ScreenshotOcrHotkeyId = "ScreenshotOcr";
    private const string NoSelectionHint = "未获取到选中文本，可直接输入";

    /// <summary>退出时等待引擎结束子进程的最长时间；超时后由 JobObject KILL_ON_JOB_CLOSE 兜底。</summary>
    private static readonly TimeSpan EngineShutdownTimeout = TimeSpan.FromSeconds(5);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showSignalRegistration;
    private ConfigService? _configService;
    private AppConfig _config = AppConfig.CreateDefault();
    private ILlmEngine? _engine;
    private ITtsEngine? _tts;
    private IOcrEngine? _ocr;
    private GlobalHotkeyManager? _hotkeys;
    private HotkeyBinder? _hotkeyBinder;
    private TrayController? _tray;
    private TranslateWindow? _window;
    private SettingsWindow? _settings;
    private ModelManagerWindow? _modelManager;
    private UpdateWindow? _updateWindow;
    private ThemeManager? _theme;
    private bool _exiting;
    private int _selectionBusy;
    private int _ocrBusy;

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

        // 1. 注销全局热键（先停掉可能唤起窗口的入口）；设置窗若还开着也一并关掉
        DisposeQuietly(_hotkeys, "GlobalHotkeyManager");
        _hotkeys = null;
        _hotkeyBinder = null;
        try
        {
            _settings?.Close();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 设置窗关闭异常（忽略）：{ex.Message}");
        }

        _settings = null;

        try
        {
            _modelManager?.Close();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 模型管理窗关闭异常（忽略）：{ex.Message}");
        }

        _modelManager = null;

        try
        {
            _updateWindow?.Close();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 更新窗关闭异常（忽略）：{ex.Message}");
        }

        _updateWindow = null;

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

        // 4. 释放 OCR / TTS 模型并结束 llama-server.exe 子进程、归还显存
        if (_ocr is not null)
        {
            try
            {
                if (!_ocr.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)))
                {
                    Trace.WriteLine("[VeloTrans] 等待 OCR 引擎释放超时（忽略）。");
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] OCR 引擎释放异常（忽略）：{ex.Message}");
            }

            _ocr = null;
        }

        if (_tts is not null)
        {
            try
            {
                if (!_tts.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)))
                {
                    Trace.WriteLine("[VeloTrans] 等待 TTS 引擎释放超时（忽略）。");
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] TTS 引擎释放异常（忽略）：{ex.Message}");
            }

            _tts = null;
        }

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
        _tts = new MultilingualTtsEngine(_config);
        _ocr = new CompositeOcrEngine(_config);
        _window = new TranslateWindow(
            _engine,
            pinned: _config.Ui.AlwaysOnTop,
            tts: _tts,
            initialWidth: _config.Ui.PopupWidth,
            initialOutputMaxHeight: _config.Ui.PopupOutputMaxHeight,
            collapseSource: _config.Ui.CollapseSource);
        _window.AttachTheme(_theme);
        _window.SettingsRequested += OpenSettings;
        _window.SizePreferenceChanged += (width, outputMaxHeight) =>
        {
            _config.Ui.PopupWidth = width;
            _config.Ui.PopupOutputMaxHeight = outputMaxHeight;
            _configService?.Save();
        };
        _window.CollapseSourceChanged += collapsed =>
        {
            _config.Ui.CollapseSource = collapsed;
            _configService?.Save();
        };

        _tray = new TrayController(
            _window,
            _config.Llm.DeviceMode,
            HotkeyRules.Normalize(_config.Hotkeys.InputPopup),
            HotkeyRules.Normalize(_config.Hotkeys.SelectionTranslate),
            HotkeyRules.Normalize(_config.Hotkeys.ScreenshotOcr));
        _tray.OpenWindowRequested += ShowWindow;
        _tray.SelectionRequested += CaptureSelection;
        _tray.ScreenshotOcrRequested += InvokeScreenshotOcr;
        _tray.ModelManagerRequested += () => OpenModelManager(isFirstRunOnboarding: false);
        _tray.SettingsRequested += OpenSettings;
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

        // 延迟 2 秒在后台预热纯 CPU TTS 模型（0 显存），让首次点击朗读即刻出声。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (!_exiting && _tts is MultilingualTtsEngine multi)
                {
                    await multi.WarmupAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] TTS 后台预热跳过：{ex.Message}");
            }
        });

        // 首次启动若未检测到核心翻译引擎（LLM）资产，自动弹出图形化引导下载窗。
        if (RuntimeAssetManager.HasMissingCoreAssets(_config))
        {
            Dispatcher.BeginInvoke(new Action(() => OpenModelManager(isFirstRunOnboarding: true)));
        }

        // 仅在用户显式开启时才后台静默检查更新（默认关闭，保持 100% 离线）。
        if (_config.Ui.AutoCheckUpdates)
        {
            _ = Task.Run(AutoCheckUpdatesInBackgroundAsync);
        }
    }

    private async Task AutoCheckUpdatesInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (_exiting || !_config.Ui.AutoCheckUpdates)
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (!AppUpdateService.ShouldRunAutoCheck(now, AppUpdateService.ReadLastCheckTimestamp()))
            {
                return;
            }

            UpdateCheckResult result = await AppUpdateService.CheckForUpdateAsync().ConfigureAwait(false);
            if (result.Error is null)
            {
                AppUpdateService.RecordLastCheckTimestamp(now);
            }

            if (!_exiting && result.HasUpdate && result.LatestRelease is not null)
            {
                ReleaseInfo release = result.LatestRelease;
                await Dispatcher.InvokeAsync(() => OpenUpdateWindow(release));
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 后台自动检查更新失败（静默忽略）：{ex.Message}");
        }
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

    /// <summary>
    /// 注册划词翻译 / 输入弹窗 / 截图 OCR 三个热键。热键冲突不是致命问题：仍可从托盘打开窗口。
    /// 之后由设置窗保存经 <see cref="ApplyHotkeys"/> 重新绑定。
    /// </summary>
    private void RegisterGlobalHotkeys()
    {
        try
        {
            var hotkeys = new GlobalHotkeyManager();
            _hotkeys = hotkeys;
            hotkeys.CallbackError += OnHotkeyCallbackError;
            _hotkeyBinder = new HotkeyBinder(hotkeys);

            foreach (KeyValuePair<string, string> error in ApplyHotkeys())
            {
                ReportHotkeyFailure(HotkeyTextOf(error.Key) ?? error.Key, error.Value);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 全局热键初始化失败：{ex.Message}");
            ReportHotkeyFailure(string.Empty, ex.Message);
        }
    }

    /// <summary>按当前配置重新注册全部热键，返回注册失败的条目（id → 原因）；失败条目已回滚到之前的注册状态。</summary>
    private IReadOnlyDictionary<string, string> ApplyHotkeys()
    {
        if (_hotkeyBinder is null)
        {
            return new Dictionary<string, string>();
        }

        return _hotkeyBinder.Configure(
        [
            new HotkeyBinding(SelectionTranslateHotkeyId, _config.Hotkeys.SelectionTranslate, CaptureSelection),
            new HotkeyBinding(InputPopupHotkeyId, _config.Hotkeys.InputPopup, ShowWindow),
            new HotkeyBinding(ScreenshotOcrHotkeyId, _config.Hotkeys.ScreenshotOcr, InvokeScreenshotOcr),
        ]);
    }

    private void InvokeScreenshotOcr()
    {
        if (_exiting || Interlocked.Exchange(ref _ocrBusy, 1) != 0)
        {
            return;
        }

        RunSafely(CaptureAndRecognizeAsync(), "截图 OCR");
    }

    private async Task CaptureAndRecognizeAsync()
    {
        try
        {
            if (_window is { IsVisible: true })
            {
                _window.HideCard();
                // 给 DWM 一帧时间把浮窗从合成桌面移除，避免截进自己。
                await Task.Delay(60).ConfigureAwait(true);
            }

            if (_exiting || _window is null)
            {
                return;
            }

            VirtualScreenCapture capture = ScreenCaptureHelper.CaptureVirtualScreen();
            var overlay = new ScreenshotOverlayWindow(capture);
            bool? confirmed = overlay.ShowDialog();
            if (confirmed != true || overlay.Result is null || _exiting)
            {
                return;
            }

            ScreenshotSelectionResult selection = overlay.Result;
            _window.ShowForOcrPending(selection.AnchorDipX, selection.AnchorDipY, selection.WorkArea, selection.PhysicalAnchor);

            string text = await Task.Run(() => _ocr!.RecognizeAsync(selection.PngBytes)).ConfigureAwait(true);
            if (_exiting)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                _window.CompleteOcr(text, selection.AnchorDipX, selection.AnchorDipY, selection.WorkArea, selection.PhysicalAnchor);
            }
            else
            {
                _window.FailOcrInPlace("未识别到文字，可重试或直接输入");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[VeloTrans] 截图 OCR 失败：{ex}");
            if (!_exiting && _window is not null)
            {
                _window.FailOcrInPlace($"OCR 识别失败：{ex.Message}");
            }
        }
        finally
        {
            Volatile.Write(ref _ocrBusy, 0);
        }
    }

    private string? HotkeyTextOf(string id)
        => id switch
        {
            SelectionTranslateHotkeyId => _config.Hotkeys.SelectionTranslate,
            InputPopupHotkeyId => _config.Hotkeys.InputPopup,
            ScreenshotOcrHotkeyId => _config.Hotkeys.ScreenshotOcr,
            _ => null,
        };

    private void ReportHotkeyFailure(string hotkeyText, string? error)
        => _tray?.ShowBalloon(
            "VeloTrans",
            string.IsNullOrEmpty(hotkeyText)
                ? $"全局热键注册失败：{error}。可双击托盘图标或右键菜单打开翻译窗口。"
                : $"全局热键 {hotkeyText} 注册失败：{error}。可双击托盘图标或右键菜单打开翻译窗口。");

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
                _window.ShowForSelection(
                    result.Text!,
                    result.Position.Cursor.X,
                    result.Position.Cursor.Y,
                    result.Position.WorkArea,
                    result.Position.Physical);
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
        if (mode == DeviceMode.CpuOnly && _tts is MultilingualTtsEngine multi && multi.IsQwen3RunningOnGpu)
        {
            await multi.ReleaseAsync().ConfigureAwait(false);
        }

        _configService?.Save();
        await Dispatcher.InvokeAsync(() => _tray?.SetDeviceMode(mode));
    }

    private void OnReleaseRequested()
    {
        RunSafely(
            Task.WhenAll(
                _engine!.ReleaseAsync(),
                _tts?.ReleaseAsync() ?? Task.CompletedTask,
                _ocr?.ReleaseAsync() ?? Task.CompletedTask),
            "释放显存 / 模型");
    }

    private void OnHotkeyCallbackError(string id, Exception exception)
    {
        Trace.WriteLine($"[VeloTrans] 热键 {id} 回调异常：{exception.Message}");
    }

    // ------------------------------------------------------------------ 设置窗

    /// <summary>打开设置窗（单例）：已打开则激活前置。</summary>
    private void OpenSettings()
    {
        if (_exiting)
        {
            return;
        }

        if (_window is { IsVisible: true, IsPinned: false })
        {
            // 打开设置窗时收起未固定的置顶浮窗，避免遮挡设置界面。
            _window.HideCard();
        }

        if (_settings is null)
        {
            // 不设 Owner：浮窗会临时置顶抢前台，被它拥有的窗口会跟着置顶。
            var window = new SettingsWindow
            {
                Commit = CommitSettings,
                GetCachedBenchmark = () => (_engine as LlamaServerManager)?.GetCachedBenchmark(),
                RunDeviceBenchmark = ct => _engine is LlamaServerManager mgr
                    ? mgr.RunDeviceBenchmarkAsync(ct)
                    : throw new InvalidOperationException("当前翻译引擎不支持硬件测速。"),
                PreviewVoice = (lang, voice, ct) => _tts is MultilingualTtsEngine multi
                    ? multi.PreviewVoiceAsync(lang, voice, ct)
                    : Task.CompletedTask,
                CheckForUpdates = async ct =>
                {
                    UpdateCheckResult result = await AppUpdateService.CheckForUpdateAsync(ct: ct).ConfigureAwait(false);
                    if (result.Error is null)
                    {
                        AppUpdateService.RecordLastCheckTimestamp(DateTimeOffset.UtcNow);
                    }

                    return result;
                },
            };
            _theme?.AttachTitleBar(window);
            window.RecordingChanged += paused => _hotkeyBinder?.SetPaused(paused);
            window.ModelManagerRequested += () => OpenModelManager(isFirstRunOnboarding: false);
            window.UpdateAvailable += OpenUpdateWindow;
            // 录制中途直接关窗时焦点事件不保证送达：这里兜底恢复全局热键。
            window.Closed += (_, _) =>
            {
                _hotkeyBinder?.SetPaused(false);
                _settings = null;
            };
            try
            {
                window.LoadFrom(_config);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 设置窗填充失败：{ex.Message}");
            }

            _settings = window;
        }

        _settings.Show();
        if (_settings.WindowState == Wpf.WindowState.Minimized)
        {
            _settings.WindowState = Wpf.WindowState.Normal;
        }

        _settings.Activate();
    }

    /// <summary>打开离线模型管理 / 首次引导窗（单例）。</summary>
    private void OpenModelManager(bool isFirstRunOnboarding)
    {
        if (_exiting)
        {
            return;
        }

        if (_window is { IsVisible: true, IsPinned: false })
        {
            _window.HideCard();
        }

        if (_modelManager is null)
        {
            var window = new ModelManagerWindow(_config, isFirstRunOnboarding);
            _theme?.AttachTitleBar(window);
            window.AssetsUpdated += () =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (!_exiting && _tts is MultilingualTtsEngine multi)
                        {
                            await multi.WarmupAsync().ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[VeloTrans] 下载后 TTS 预热跳过：{ex.Message}");
                    }
                });
            };
            window.Closed += (_, _) => _modelManager = null;
            _modelManager = window;
        }
        else
        {
            _modelManager.RefreshStatus();
        }

        _modelManager.Show();
        if (_modelManager.WindowState == Wpf.WindowState.Minimized)
        {
            _modelManager.WindowState = Wpf.WindowState.Normal;
        }

        _modelManager.Activate();
    }

    /// <summary>打开新版本提示与一键升级窗口（单例）。</summary>
    private void OpenUpdateWindow(ReleaseInfo release)
    {
        if (_exiting)
        {
            return;
        }

        if (_window is { IsVisible: true, IsPinned: false })
        {
            _window.HideCard();
        }

        if (_updateWindow is null)
        {
            var window = new UpdateWindow(AppUpdateService.GetCurrentVersion(), release)
            {
                RequestAppExit = ExitApplication,
            };
            _theme?.AttachTitleBar(window);
            window.Closed += (_, _) => _updateWindow = null;
            _updateWindow = window;
        }

        _updateWindow.Show();
        if (_updateWindow.WindowState == Wpf.WindowState.Minimized)
        {
            _updateWindow.WindowState = Wpf.WindowState.Normal;
        }

        _updateWindow.Activate();
    }

    /// <summary>
    /// 保存设置：先试探性重新注册热键（任一失败即整体回滚、不写配置，窗口保持打开），
    /// 通过后写回 <see cref="AppConfig"/> 并落盘，再立即应用主题、置顶、开机自启与设备模式。
    /// </summary>
    private IReadOnlyList<SettingsError> CommitSettings(SettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        IReadOnlyDictionary<string, string> hotkeyErrors = _hotkeyBinder?.Configure(
        [
            new HotkeyBinding(SelectionTranslateHotkeyId, draft.SelectionTranslate, CaptureSelection),
            new HotkeyBinding(InputPopupHotkeyId, draft.InputPopup, ShowWindow),
            new HotkeyBinding(ScreenshotOcrHotkeyId, draft.ScreenshotOcr, InvokeScreenshotOcr),
        ]) ?? new Dictionary<string, string>();

        if (hotkeyErrors.Count > 0)
        {
            return hotkeyErrors
                .Select(kv => new SettingsError(HotkeyRules.HotkeyField(kv.Key), kv.Value))
                .ToList();
        }

        bool deviceChanged = draft.DeviceMode != _config.Llm.DeviceMode;
        draft.ApplyTo(_config);

        List<SettingsError> warnings = [];
        try
        {
            if (_configService is not null)
            {
                _configService.Save();
            }
            else
            {
                warnings.Add(new SettingsError(string.Empty, "配置文件不可用，本次修改仅在本次运行期间生效"));
            }
        }
        catch (Exception ex)
        {
            warnings.Add(new SettingsError(string.Empty, $"设置已生效，但写入配置文件失败：{ex.Message}"));
        }

        try
        {
            if (_theme is not null)
            {
                _theme.SetPreference(draft.Theme);
                _theme.Apply();
            }
        }
        catch (Exception ex)
        {
            warnings.Add(new SettingsError(string.Empty, $"主题切换失败：{ex.Message}"));
        }

        _window?.SetPinned(draft.AlwaysOnTop);

        try
        {
            // 值已是目标状态时不写注册表。
            if (StartupManager.IsEnabled() != draft.StartWithWindows)
            {
                StartupManager.SetEnabled(draft.StartWithWindows);
            }
        }
        catch (Exception ex)
        {
            warnings.Add(new SettingsError(string.Empty, $"设置已保存，但开机自启未能生效：{ex.Message}"));
        }

        _tray?.UpdateHotkeyHints(
            _config.Hotkeys.InputPopup,
            _config.Hotkeys.SelectionTranslate,
            _config.Hotkeys.ScreenshotOcr);

        if (deviceChanged && !_exiting)
        {
            RunSafely(ApplyDeviceModeAsync(draft.DeviceMode), $"切换设备模式（{draft.DeviceMode}）");
        }

        return warnings;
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
