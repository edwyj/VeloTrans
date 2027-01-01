using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using VeloTrans.App.Controls;
using VeloTrans.App.Runtime;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Llm;
using VeloTrans.Engine.Tts;
// WinForms 的全局 using 会带进同名类型，这里固定为 WPF / Core 的。
using Button = System.Windows.Controls.Button;
using CoreLanguage = VeloTrans.Core.Language;
using TextBox = System.Windows.Controls.TextBox;
using ComboBox = System.Windows.Controls.ComboBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace VeloTrans.App;

/// <summary>
/// 极简设置窗（单页分组卡片）。本类只负责界面的读写与错误展示；校验在 <see cref="SettingsDraft.Validate"/>，
/// 落盘、热键 / 主题 / 自启 / 设备模式的实际应用由 <see cref="Commit"/> 回调交给 <see cref="App"/> 完成。
/// 录制快捷键期间通过 <see cref="RecordingChanged"/> 让外部暂停全局热键，避免把应用自己呼出来。
/// </summary>
public partial class SettingsWindow : Window
{
    private const int WM_SYSCHAR = 0x0106;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_KEYMENU = 0xF100;

    private readonly Dictionary<string, TextBlock> _errorBlocks;
    private HwndSource? _source;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _deviceBenchCts;
    private CancellationTokenSource? _previewVoiceCts;
    private string _preservedTtsModelDir = "runtime/models/tts/kokoro-multi-lang-v1_1";
    private int _preservedTtsSpeakerId;
    private double _preservedTtsSpeed = 1.0;
    private int _recordingCount;

    public SettingsWindow()
    {
        InitializeComponent();
        PopulateVoiceBoxes();

        _errorBlocks = new Dictionary<string, TextBlock>(StringComparer.Ordinal)
        {
            [HotkeyRules.HotkeyField("SelectionTranslate")] = SelectionHotkeyError,
            [HotkeyRules.HotkeyField("InputPopup")] = InputHotkeyError,
            [HotkeyRules.HotkeyField("ScreenshotOcr")] = OcrHotkeyError,
            ["llm.MinFreeVramMb"] = MinFreeVramError,
            ["llm.YieldVramThresholdMb"] = YieldVramError,
            ["llm.IdleTimeoutSeconds"] = IdleTimeoutError,
            ["llm.ServerPath"] = ServerPathError,
            ["llm.ModelPath"] = ModelPathError,
            ["ui.Theme"] = ThemeError,
            ["tts.Engine"] = TtsError,
            ["tts.ChineseVoice"] = TtsError,
            ["tts.EnglishVoice"] = TtsError,
            ["tts.JapaneseVoice"] = TtsError,
            ["tts.ModelDir"] = TtsError,
            ["tts.SpeakerId"] = TtsError,
            ["tts.Speed"] = TtsError,
            ["tts.Volume"] = TtsError,
            ["ocr.Engine"] = OcrEngineError,
            ["ocr.ModelDir"] = OcrModelDirError,
        };

        foreach (HotkeyBox box in new[] { SelectionHotkeyBox, InputHotkeyBox, OcrHotkeyBox })
        {
            box.RecordingChanged += OnHotkeyRecordingChanged;
        }

        PreviewKeyDown += OnWindowPreviewKeyDown;
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    /// <summary>保存动作：校验通过后由外部应用全部设置；返回需要用户修改的错误（非空则窗口保持打开）。</summary>
    public Func<SettingsDraft, IReadOnlyList<SettingsError>>? Commit { get; set; }

    /// <summary>任一快捷键录入框开始（true）或结束（false）录制。</summary>
    public event Action<bool>? RecordingChanged;

    /// <summary>请求打开离线模型管理窗。</summary>
    public event Action? ModelManagerRequested;

    /// <summary>手动检查更新回调。</summary>
    public Func<CancellationToken, Task<UpdateCheckResult>>? CheckForUpdates { get; set; }

    /// <summary>检测到新版本时触发，由宿主打开更新弹窗。</summary>
    public event Action<ReleaseInfo>? UpdateAvailable;

    /// <summary>读取已有硬件推理测速缓存。</summary>
    public Func<DeviceBenchmarkResult?>? GetCachedBenchmark { get; set; }

    /// <summary>运行 CPU 与 GPU 微基准测速。</summary>
    public Func<CancellationToken, Task<DeviceBenchmarkResult>>? RunDeviceBenchmark { get; set; }

    /// <summary>试听指定语种的 Qwen3-TTS 音色。</summary>
    public Func<CoreLanguage, string, CancellationToken, Task>? PreviewVoice { get; set; }

    /// <summary>是否有快捷键录入框正在录制。</summary>
    public bool IsRecordingHotkey => _recordingCount > 0;

    /// <summary>用当前配置填充表单，并清掉上一轮的错误提示。</summary>
    public void LoadFrom(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        SettingsDraft draft = SettingsDraft.FromConfig(config);

        SelectionHotkeyBox.Value = draft.SelectionTranslate;
        InputHotkeyBox.Value = draft.InputPopup;
        OcrHotkeyBox.Value = draft.ScreenshotOcr;

        DeviceModeBox.SelectedIndex = (int)draft.DeviceMode;
        MinFreeVramBox.Text = draft.MinFreeVramMb.ToString();
        YieldVramBox.Text = draft.YieldVramThresholdMb.ToString();
        IdleTimeoutBox.Text = draft.IdleTimeoutSeconds.ToString();
        ServerPathBox.Text = draft.ServerPath;
        ModelPathBox.Text = draft.ModelPath;

        ThemeBox.SelectedIndex = IndexOf(SettingsDraft.Themes, draft.Theme);
        StartWithWindowsBox.IsChecked = draft.StartWithWindows;
        AlwaysOnTopBox.IsChecked = draft.AlwaysOnTop;
        AutoCheckUpdatesBox.IsChecked = draft.AutoCheckUpdates;
        VersionValueText.Text = $"v{AppUpdateService.GetCurrentVersion().ToString(3)}";
        UpdateCheckStatusText.Text = string.Empty;
        RefreshDeviceBenchStatus();

        _preservedTtsModelDir = draft.TtsModelDir;
        _preservedTtsSpeakerId = draft.TtsSpeakerId;
        _preservedTtsSpeed = draft.TtsSpeed;
        TtsEngineBox.SelectedIndex = IndexOf(SettingsDraft.TtsEngines, draft.TtsEngine);
        UpdateQwenVoicePanelState();
        SelectVoice(ChineseVoiceBox, draft.TtsChineseVoice, CoreLanguage.Chinese);
        SelectVoice(EnglishVoiceBox, draft.TtsEnglishVoice, CoreLanguage.English);
        SelectVoice(JapaneseVoiceBox, draft.TtsJapaneseVoice, CoreLanguage.Japanese);
        int volumePercent = (int)Math.Round(Math.Clamp(draft.TtsVolume, SettingsDraft.MinVolume, SettingsDraft.MaxVolume) * 100.0);
        TtsVolumeSlider.Value = volumePercent;
        TtsVolumeValueText.Text = $"{volumePercent}%";
        OcrEngineBox.SelectedIndex = IndexOf(SettingsDraft.OcrEngines, draft.OcrEngine);
        OcrModelDirBox.Text = draft.OcrModelDir;
        AutoMergeLinesBox.IsChecked = draft.OcrAutoMergeLines;

        ClearErrors();
    }

    // ------------------------------------------------------------------ 保存 / 取消

    private void SaveButton_Click(object sender, RoutedEventArgs e) => TrySave();

    /// <summary>
    /// 读取并校验表单，通过后交给 <see cref="Commit"/> 应用。
    /// 返回是否保存成功（成功即已关闭窗口）；失败时错误显示在对应字段旁，窗口与用户输入都保留。
    /// </summary>
    public bool TrySave()
    {
        ClearErrors();

        List<SettingsError> errors = [];
        SettingsDraft draft = ReadForm(errors);
        errors.AddRange(draft.Validate());
        if (errors.Count > 0)
        {
            ShowErrors(errors);
            return false;
        }

        IReadOnlyList<SettingsError> commitErrors;
        try
        {
            commitErrors = Commit?.Invoke(draft) ?? [];
        }
        catch (Exception ex)
        {
            // 设置未能应用：窗口保持打开，用户的输入都在，不丢配置。
            commitErrors = [new SettingsError(string.Empty, $"保存失败：{ex.Message}")];
        }

        ShowErrors(commitErrors);
        if (commitErrors.Count > 0)
        {
            return false;
        }

        Close();
        return true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ManageModelsButton_Click(object sender, RoutedEventArgs e) => ModelManagerRequested?.Invoke();

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (CheckForUpdates is null || _updateCheckCts is not null)
        {
            return;
        }

        _updateCheckCts = new CancellationTokenSource();
        CheckUpdateButton.IsEnabled = false;
        UpdateCheckStatusText.Text = "正在检查…";
        UpdateCheckStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        try
        {
            UpdateCheckResult result = await CheckForUpdates(_updateCheckCts.Token).ConfigureAwait(true);
            if (result.Error is not null)
            {
                UpdateCheckStatusText.Text = result.Error;
                UpdateCheckStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                return;
            }

            if (result.HasUpdate && result.LatestRelease is not null)
            {
                UpdateCheckStatusText.Text = $"发现新版本 v{result.LatestRelease.Version.ToString(3)}";
                UpdateCheckStatusText.SetResourceReference(TextBlock.ForegroundProperty, "GpuBrush");
                UpdateAvailable?.Invoke(result.LatestRelease);
                return;
            }

            UpdateCheckStatusText.Text = "已是最新版本";
            UpdateCheckStatusText.SetResourceReference(TextBlock.ForegroundProperty, "GpuBrush");
        }
        catch (OperationCanceledException)
        {
            UpdateCheckStatusText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            UpdateCheckStatusText.Text = $"检查失败：{ex.Message}";
            UpdateCheckStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            _updateCheckCts?.Dispose();
            _updateCheckCts = null;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>读取表单为草稿；无法解析的数字记入 <paramref name="errors"/>（该字段取 0，不再重复报范围错误）。</summary>
    private SettingsDraft ReadForm(List<SettingsError> errors)
    {
        var draft = new SettingsDraft
        {
            SelectionTranslate = SelectionHotkeyBox.Value,
            InputPopup = InputHotkeyBox.Value,
            ScreenshotOcr = OcrHotkeyBox.Value,
            DeviceMode = DeviceModeBox.SelectedIndex == (int)DeviceMode.CpuOnly ? DeviceMode.CpuOnly : DeviceMode.Auto,
            ServerPath = ServerPathBox.Text,
            ModelPath = ModelPathBox.Text,
            Theme = SelectedTag(ThemeBox, SettingsDraft.Themes) ?? "System",
            StartWithWindows = StartWithWindowsBox.IsChecked == true,
            AlwaysOnTop = AlwaysOnTopBox.IsChecked == true,
            AutoCheckUpdates = AutoCheckUpdatesBox.IsChecked == true,
            TtsEngine = SelectedTag(TtsEngineBox, SettingsDraft.TtsEngines) ?? "Auto",
            TtsChineseVoice = SelectedVoice(ChineseVoiceBox, CoreLanguage.Chinese),
            TtsEnglishVoice = SelectedVoice(EnglishVoiceBox, CoreLanguage.English),
            TtsJapaneseVoice = SelectedVoice(JapaneseVoiceBox, CoreLanguage.Japanese),
            TtsModelDir = _preservedTtsModelDir,
            TtsSpeakerId = _preservedTtsSpeakerId,
            TtsSpeed = _preservedTtsSpeed,
            OcrEngine = SelectedTag(OcrEngineBox, SettingsDraft.OcrEngines) ?? "RapidOcr",
            OcrModelDir = OcrModelDirBox.Text,
            OcrAutoMergeLines = AutoMergeLinesBox.IsChecked == true,
        };

        draft.MinFreeVramMb = ReadInt(MinFreeVramBox, "llm.MinFreeVramMb", "最小可用显存", errors);
        draft.YieldVramThresholdMb = ReadInt(YieldVramBox, "llm.YieldVramThresholdMb", "显存礼让阈值", errors);
        draft.IdleTimeoutSeconds = ReadInt(IdleTimeoutBox, "llm.IdleTimeoutSeconds", "空闲释放时长", errors);
        draft.TtsVolume = Math.Clamp(Math.Round(TtsVolumeSlider.Value) / 100.0, SettingsDraft.MinVolume, SettingsDraft.MaxVolume);
        return draft;
    }

    private void TtsVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TtsVolumeValueText is not null)
        {
            TtsVolumeValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private static int ReadInt(TextBox box, string field, string label, List<SettingsError> errors)
    {
        if (SettingsDraft.TryParseInt(box.Text, out int value))
        {
            return value;
        }

        errors.Add(new SettingsError(field, $"{label}须为整数"));
        return 0;
    }

    /// <summary>配置值在候选列表中的序号（忽略大小写）；无法识别取第 0 项（默认值）。</summary>
    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], value, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>下拉框选中项对应的配置值（列表顺序与 ComboBoxItem 一一对应）。</summary>
    private static string? SelectedTag(ComboBox box, IReadOnlyList<string> values)
        => box.SelectedIndex >= 0 && box.SelectedIndex < values.Count ? values[box.SelectedIndex] : null;

    private void ServerBrowseButton_Click(object sender, RoutedEventArgs e)
        => BrowseInto(ServerPathBox, "llama-server (llama-server.exe)|llama-server.exe|可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*");

    private void ModelBrowseButton_Click(object sender, RoutedEventArgs e)
        => BrowseInto(ModelPathBox, "GGUF 模型 (*.gguf)|*.gguf|所有文件 (*.*)|*.*");

    private void BrowseInto(TextBox box, string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
        {
            box.Text = dialog.FileName;
        }
    }

    // ------------------------------------------------------------------ 错误展示

    private void ClearErrors()
    {
        foreach (TextBlock block in _errorBlocks.Values)
        {
            block.Text = string.Empty;
        }

        StatusText.Text = string.Empty;
    }

    /// <summary>把错误写到对应字段旁的红字；没有对应字段的写到底栏状态行。全部保留在窗口内供用户修改。</summary>
    private void ShowErrors(IReadOnlyList<SettingsError> errors)
    {
        List<SettingsError> unplaced = [];
        foreach (IGrouping<string, SettingsError> group in errors.GroupBy(e => e.Field, StringComparer.Ordinal))
        {
            if (_errorBlocks.TryGetValue(group.Key, out TextBlock? block))
            {
                block.Text = string.Join(Environment.NewLine, group.Select(g => g.Message).Distinct());
            }
            else
            {
                unplaced.AddRange(group);
            }
        }

        StatusText.Text = unplaced.Count > 0
            ? string.Join("；", unplaced.Select(u => u.Message).Distinct())
            : errors.Count == 0 ? string.Empty : "有设置项需要修改，请查看红字提示";

        // 滚动到第一条出错的字段。
        TextBlock? first = _errorBlocks.Values.FirstOrDefault(b => b.Text.Length > 0);
        if (first is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => first.BringIntoView()));
        }
    }

    // ------------------------------------------------------------------ 快捷键录制

    private void OnHotkeyRecordingChanged(HotkeyBox box, bool recording)
    {
        _recordingCount = Math.Max(0, _recordingCount + (recording ? 1 : -1));
        RecordingChanged?.Invoke(recording);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 录制框自己处理 Esc（取消本次编辑）；其余情况 Esc 关闭设置窗。
        if (e.Key == Key.Escape && e.OriginalSource is not HotkeyBox)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(WindowHook);
    }

    /// <summary>
    /// 录制期间吞掉 Alt 组合键产生的 WM_SYSCHAR / SC_KEYMENU，避免录 Alt+Space 时弹出窗口的系统菜单。
    /// （WM_SYSKEYDOWN 不拦，仍交给 WPF 生成 PreviewKeyDown。）
    /// </summary>
    private nint WindowHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_recordingCount > 0
            && (msg == WM_SYSCHAR || (msg == WM_SYSCOMMAND && (wParam & 0xFFF0) == SC_KEYMENU)))
        {
            handled = true;
        }

        return 0;
    }

    private void RefreshDeviceBenchStatus()
    {
        DeviceBenchmarkResult? cached = GetCachedBenchmark?.Invoke();
        if (cached is null)
        {
            DeviceBenchButton.Content = "检测最佳设备";
            DeviceBenchStatusText.Text = "点击可实测 CPU 与显卡速度";
            DeviceBenchStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return;
        }

        ApplyDeviceBenchResult(cached);
    }

    private void ApplyDeviceBenchResult(DeviceBenchmarkResult result)
    {
        DeviceBenchButton.Content = "重新测速";
        string winner = result.RecommendedBackend == ExecutionBackend.Gpu ? "GPU" : "CPU";
        DeviceBenchStatusText.Text = $"CPU {result.CpuTokensPerSec:F1} · GPU {result.GpuTokensPerSec:F1} tok/s → {winner}";
        DeviceBenchStatusText.SetResourceReference(TextBlock.ForegroundProperty, "GpuBrush");
    }

    private async void DeviceBenchButton_Click(object sender, RoutedEventArgs e)
    {
        if (RunDeviceBenchmark is null || _deviceBenchCts is not null)
        {
            return;
        }

        _deviceBenchCts = new CancellationTokenSource();
        DeviceBenchButton.IsEnabled = false;
        DeviceBenchStatusText.Text = "正在测速（约 5–15 秒）…";
        DeviceBenchStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        try
        {
            DeviceBenchmarkResult result = await RunDeviceBenchmark(_deviceBenchCts.Token).ConfigureAwait(true);
            ApplyDeviceBenchResult(result);
        }
        catch (OperationCanceledException)
        {
            RefreshDeviceBenchStatus();
        }
        catch (Exception ex)
        {
            DeviceBenchStatusText.Text = ex.Message;
            DeviceBenchStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        }
        finally
        {
            _deviceBenchCts?.Dispose();
            _deviceBenchCts = null;
            DeviceBenchButton.IsEnabled = true;
        }
    }

    private void TtsEngineBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateQwenVoicePanelState();

    private void UpdateQwenVoicePanelState()
    {
        if (QwenVoicePanel is null || TtsEngineBox is null)
        {
            return;
        }

        bool isLightweight = string.Equals(
            SelectedTag(TtsEngineBox, SettingsDraft.TtsEngines),
            "Lightweight",
            StringComparison.OrdinalIgnoreCase);
        QwenVoicePanel.IsEnabled = !isLightweight;
        QwenVoicePanel.Opacity = isLightweight ? 0.55 : 1.0;
    }

    private void PopulateVoiceBoxes()
    {
        foreach (ComboBox box in new[] { ChineseVoiceBox, EnglishVoiceBox, JapaneseVoiceBox })
        {
            box.Items.Clear();
            foreach (Qwen3VoiceOption voice in Qwen3TtsEngine.SupportedVoices)
            {
                box.Items.Add(new ComboBoxItem
                {
                    Content = voice.DisplayName,
                    Tag = voice.Id,
                });
            }
        }
    }

    private static void SelectVoice(ComboBox box, string? voiceId, CoreLanguage language)
    {
        string normalized = Qwen3TtsEngine.NormalizeVoice(voiceId, language);
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }

        if (box.Items.Count > 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private static string SelectedVoice(ComboBox box, CoreLanguage language)
        => box.SelectedItem is ComboBoxItem item && item.Tag is string id
            ? Qwen3TtsEngine.NormalizeVoice(id, language)
            : Qwen3TtsEngine.GetDefaultVoice(language);

    private void PreviewChineseVoiceButton_Click(object sender, RoutedEventArgs e)
        => _ = PreviewVoiceAsync(CoreLanguage.Chinese, ChineseVoiceBox, PreviewChineseVoiceButton);

    private void PreviewEnglishVoiceButton_Click(object sender, RoutedEventArgs e)
        => _ = PreviewVoiceAsync(CoreLanguage.English, EnglishVoiceBox, PreviewEnglishVoiceButton);

    private void PreviewJapaneseVoiceButton_Click(object sender, RoutedEventArgs e)
        => _ = PreviewVoiceAsync(CoreLanguage.Japanese, JapaneseVoiceBox, PreviewJapaneseVoiceButton);

    private async Task PreviewVoiceAsync(CoreLanguage language, ComboBox box, Button button)
    {
        if (PreviewVoice is null)
        {
            return;
        }

        _previewVoiceCts?.Cancel();
        _previewVoiceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewVoiceCts = cts;

        string voiceId = SelectedVoice(box, language);
        TtsError.Text = string.Empty;
        string originalLabel = button.Content as string ?? "试听";
        button.Content = "试听中…";

        try
        {
            await PreviewVoice(language, voiceId, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_previewVoiceCts, cts))
            {
                TtsError.Text = $"试听失败：{ex.Message}";
            }
        }
        finally
        {
            button.Content = originalLabel;
            if (ReferenceEquals(_previewVoiceCts, cts))
            {
                _previewVoiceCts = null;
                cts.Dispose();
            }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        _deviceBenchCts?.Cancel();
        _deviceBenchCts?.Dispose();
        _deviceBenchCts = null;
        _previewVoiceCts?.Cancel();
        _previewVoiceCts?.Dispose();
        _previewVoiceCts = null;
        _source?.RemoveHook(WindowHook);
        _source = null;
        RecordingChanged = null;
        CheckForUpdates = null;
        UpdateAvailable = null;
        GetCachedBenchmark = null;
        RunDeviceBenchmark = null;
        PreviewVoice = null;
        Commit = null;
    }
}
