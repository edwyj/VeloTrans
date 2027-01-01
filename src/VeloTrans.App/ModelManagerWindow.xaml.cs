using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using VeloTrans.App.Runtime;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Paths;
using VeloTrans.Win32;
using WpfMessageBox = System.Windows.MessageBox;
using WpfBrush = System.Windows.Media.Brush;

namespace VeloTrans.App;

/// <summary>
/// 图形化离线模型管理与首次运行引导窗口。
/// 支持一键下载缺失组件、分模块下载/重下、镜像切换（Hugging Face / ModelScope）、断点续传与打开数据目录。
/// </summary>
public partial class ModelManagerWindow : Window
{
    private readonly AppConfig _config;
    private readonly bool _isFirstRunOnboarding;
    private readonly bool _initializingTier;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;
    private bool _allReady;

    public event Action? AssetsUpdated;

    public ModelManagerWindow(AppConfig config, bool isFirstRunOnboarding = false)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _isFirstRunOnboarding = isFirstRunOnboarding;
        _initializingTier = true;
        InitializeComponent();

        string runtimeDir = Path.Combine(PathResolver.GetRuntimeBaseDirectory(), "runtime");
        DataDirText.Text = runtimeDir;
        DataDirText.ToolTip = runtimeDir;

        TtsModelTier recommended = RuntimeAssetManager.RecommendTtsTier(_config, NvmlDxgiGpuMonitor.HasDiscreteGpu());
        TtsTierBox.SelectedIndex = recommended == TtsModelTier.LightweightCpu ? 1 : 0;
        _initializingTier = false;

        Closing += OnWindowClosing;
        RefreshStatus();
    }

    private TtsModelTier SelectedTtsTier
        => TtsTierBox?.SelectedIndex == 1 ? TtsModelTier.LightweightCpu : TtsModelTier.Qwen3Hd;

    private void TtsTierBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingTier || !IsLoaded)
        {
            return;
        }

        RefreshStatus();
    }

    public void RefreshStatus()
    {
        TtsModelTier selectedTier = SelectedTtsTier;
        TtsModelTier otherTier = selectedTier == TtsModelTier.Qwen3Hd
            ? TtsModelTier.LightweightCpu
            : TtsModelTier.Qwen3Hd;

        IReadOnlyList<ComponentStatus> statuses = RuntimeAssetManager.InspectStatus(_config, selectedTier);
        ComponentStatus otherTtsStatus = RuntimeAssetManager.InspectTtsTierStatus(_config, otherTier);
        bool anyTtsReady = false;

        foreach (ComponentStatus status in statuses)
        {
            if (status.Kind is RuntimeComponentKind.Tts or RuntimeComponentKind.TtsLight)
            {
                anyTtsReady = status.IsReady || otherTtsStatus.IsReady;
                ApplyTtsStatus(status, otherTtsStatus);
            }
            else
            {
                ApplyComponentStatus(status);
            }
        }

        bool llmReady = statuses.First(s => s.Kind == RuntimeComponentKind.Llm).IsReady;
        bool ocrReady = statuses.First(s => s.Kind == RuntimeComponentKind.Ocr).IsReady;
        bool anyMissing = !llmReady || !anyTtsReady || !ocrReady;
        _allReady = !anyMissing;

        if (_isFirstRunOnboarding && anyMissing)
        {
            HeaderTitle.Text = "欢迎使用 VeloTrans";
            HeaderSubtitle.Text = "使用前需下载本地模型（完成后全程离线运行，支持断点续传与镜像自动切换）。";
            CloseButton.Visibility = Visibility.Visible;
            DownloadAllButton.Visibility = Visibility.Visible;
            DownloadAllButton.IsEnabled = !_isDownloading;
            DownloadAllButton.Content = "一键下载全部";
        }
        else if (_isFirstRunOnboarding)
        {
            HeaderTitle.Text = "准备就绪";
            HeaderSubtitle.Text = "所有本地模型均已就绪，现在可以关闭此窗口，使用快捷键开始翻译。";
            CloseButton.Visibility = Visibility.Collapsed;
            DownloadAllButton.Visibility = Visibility.Visible;
            DownloadAllButton.IsEnabled = !_isDownloading;
            DownloadAllButton.Content = "开始使用";
        }
        else if (anyMissing)
        {
            HeaderTitle.Text = "模型管理";
            HeaderSubtitle.Text = "部分本地模型尚未下载，可单独下载或点击下方一键补齐（支持断点续传与镜像自动切换）。";
            CloseButton.Visibility = Visibility.Visible;
            DownloadAllButton.Visibility = Visibility.Visible;
            DownloadAllButton.IsEnabled = !_isDownloading;
            DownloadAllButton.Content = "一键下载缺失";
        }
        else
        {
            HeaderTitle.Text = "模型管理";
            HeaderSubtitle.Text = "所有本地模型均已就绪，均可离线运行。如需修复文件，可点击对应项的「重新下载」。";
            CloseButton.Visibility = Visibility.Visible;
            DownloadAllButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyTtsStatus(ComponentStatus status, ComponentStatus otherTierStatus)
    {
        TtsSizeText.Text = status.EstimatedSizeText;
        TtsDescText.Text = status.Description;

        WpfBrush dotBrush = BrushOf(status.IsReady ? "GpuBrush" : "WarnBrush");
        WpfBrush badgeBg = BrushOf(status.IsReady ? "SuccessChipBrush" : "ChipBrush");
        WpfBrush badgeFg = BrushOf(status.IsReady ? "GpuBrush" : "WarnBrush");
        TtsDot.Fill = dotBrush;
        TtsBadgeBorder.Background = badgeBg;
        TtsBadgeText.Foreground = badgeFg;
        TtsBadgeText.Text = status.IsReady ? "已就绪" : (otherTierStatus.IsReady ? "未下载" : "待下载");
        TtsActionButton.Content = status.IsReady ? "重新下载" : "下载";

        if (status.IsReady)
        {
            TtsStatusText.Text = otherTierStatus.IsReady
                ? "两档语音包均已就绪（自动模式下独显用高清版、纯 CPU 用轻量版）。"
                : string.Empty;
            TtsStatusText.Visibility = otherTierStatus.IsReady ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (otherTierStatus.IsReady)
        {
            TtsStatusText.Text = "已安装另一档语音包，可直接使用；也可补充下载此档位。";
            TtsStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            TtsStatusText.Text = status.MissingSummary;
            TtsStatusText.Visibility = Visibility.Visible;
        }
    }

    private void ApplyComponentStatus(ComponentStatus status)
    {
        WpfBrush dotBrush = BrushOf(status.IsReady ? "GpuBrush" : "WarnBrush");
        WpfBrush badgeBg = BrushOf(status.IsReady ? "SuccessChipBrush" : "ChipBrush");
        WpfBrush badgeFg = BrushOf(status.IsReady ? "GpuBrush" : "WarnBrush");
        string badgeText = status.IsReady ? "已就绪" : "待下载";
        Visibility detailVisibility = status.IsReady ? Visibility.Collapsed : Visibility.Visible;
        string btnText = status.IsReady ? "重新下载" : "下载";

        switch (status.Kind)
        {
            case RuntimeComponentKind.Llm:
                LlmDot.Fill = dotBrush;
                LlmBadgeBorder.Background = badgeBg;
                LlmBadgeText.Foreground = badgeFg;
                LlmBadgeText.Text = badgeText;
                LlmStatusText.Text = status.MissingSummary;
                LlmStatusText.Visibility = detailVisibility;
                LlmActionButton.Content = btnText;
                break;
            case RuntimeComponentKind.Tts:
                TtsDot.Fill = dotBrush;
                TtsBadgeBorder.Background = badgeBg;
                TtsBadgeText.Foreground = badgeFg;
                TtsBadgeText.Text = badgeText;
                TtsStatusText.Text = status.MissingSummary;
                TtsStatusText.Visibility = detailVisibility;
                TtsActionButton.Content = btnText;
                break;
            case RuntimeComponentKind.Ocr:
                OcrDot.Fill = dotBrush;
                OcrBadgeBorder.Background = badgeBg;
                OcrBadgeText.Foreground = badgeFg;
                OcrBadgeText.Text = badgeText;
                OcrStatusText.Text = status.MissingSummary;
                OcrStatusText.Visibility = detailVisibility;
                OcrActionButton.Content = btnText;
                break;
        }
    }

    private DownloadMirror SelectedMirror
        => MirrorBox.SelectedIndex switch
        {
            1 => DownloadMirror.DomesticFirst,
            2 => DownloadMirror.OfficialFirst,
            _ => DownloadMirror.Auto,
        };

    private void SetBusy(bool busy)
    {
        _isDownloading = busy;
        LlmActionButton.IsEnabled = !busy;
        TtsActionButton.IsEnabled = !busy;
        OcrActionButton.IsEnabled = !busy;
        TtsTierBox.IsEnabled = !busy;
        MirrorBox.IsEnabled = !busy;
        DownloadAllButton.IsEnabled = !busy;
        CancelDownloadButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelDownloadButton.IsEnabled = busy;
        if (busy)
        {
            ProgressPanel.Visibility = Visibility.Visible;
        }
    }

    private async Task RunDownloadAsync(IReadOnlyList<RuntimeComponentKind> targets)
    {
        if (_isDownloading || targets.Count == 0)
        {
            return;
        }

        _downloadCts = new CancellationTokenSource();
        CancellationToken ct = _downloadCts.Token;
        DownloadMirror mirror = SelectedMirror;
        SetBusy(true);
        DownloadProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        ProgressStatusText.Foreground = BrushOf("MutedBrush");
        ProgressStatusText.Text = "正在准备下载…";

        var progress = new Progress<AssetDownloadProgress>(p =>
        {
            double pct = Math.Clamp(p.OverallPercent, 0, 100);
            DownloadProgressBar.Value = pct;
            ProgressPercentText.Text = $"{Math.Round(pct):0}%";
            ProgressStatusText.Text = p.StatusText;
        });

        try
        {
            await RuntimeAssetManager.DownloadComponentsAsync(targets, mirror, progress, ct);
            DownloadProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";
            ProgressStatusText.Foreground = BrushOf("GpuBrush");
            ProgressStatusText.Text = "下载并解压完成，现已可离线使用！";
            AssetsUpdated?.Invoke();
        }
        catch (OperationCanceledException)
        {
            ProgressStatusText.Foreground = BrushOf("WarnBrush");
            ProgressStatusText.Text = "已取消下载（已下载部分已保留，下次可断点续传）。";
        }
        catch (Exception ex)
        {
            ProgressStatusText.Foreground = BrushOf("ErrorBrush");
            ProgressStatusText.Text = $"下载失败：{ex.Message}";
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            SetBusy(false);
            RefreshStatus();
        }
    }

    private async void DownloadAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_allReady)
        {
            Close();
            return;
        }

        TtsModelTier selectedTier = SelectedTtsTier;
        TtsModelTier otherTier = selectedTier == TtsModelTier.Qwen3Hd
            ? TtsModelTier.LightweightCpu
            : TtsModelTier.Qwen3Hd;
        bool otherTtsReady = RuntimeAssetManager.InspectTtsTierStatus(_config, otherTier).IsReady;

        List<RuntimeComponentKind> missing = [];
        foreach (ComponentStatus status in RuntimeAssetManager.InspectStatus(_config, selectedTier))
        {
            if (status.Kind is RuntimeComponentKind.Tts or RuntimeComponentKind.TtsLight)
            {
                if (!status.IsReady && !otherTtsReady)
                {
                    missing.Add(status.Kind);
                }
            }
            else if (!status.IsReady)
            {
                missing.Add(status.Kind);
            }
        }

        await RunDownloadAsync(missing);
    }

    private async void LlmActionButton_Click(object sender, RoutedEventArgs e)
        => await RunDownloadAsync([RuntimeComponentKind.Llm]);

    private async void TtsActionButton_Click(object sender, RoutedEventArgs e)
        => await RunDownloadAsync([SelectedTtsTier == TtsModelTier.LightweightCpu ? RuntimeComponentKind.TtsLight : RuntimeComponentKind.Tts]);

    private async void OcrActionButton_Click(object sender, RoutedEventArgs e)
        => await RunDownloadAsync([RuntimeComponentKind.Ocr]);

    private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        CancelDownloadButton.IsEnabled = false;
        ProgressStatusText.Text = "正在取消…";
    }

    private void OpenDataDirButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string runtimeDir = Path.Combine(PathResolver.GetRuntimeBaseDirectory(), "runtime");
            Directory.CreateDirectory(runtimeDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = runtimeDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, $"无法打开目录：{ex.Message}", "VeloTrans", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isDownloading)
        {
            return;
        }

        MessageBoxResult answer = WpfMessageBox.Show(
            this,
            "正在下载离线模型，确定要取消并关闭吗？（已下载部分会保留供下次续传）",
            "VeloTrans",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _downloadCts?.Cancel();
    }

    private WpfBrush BrushOf(string key)
        => TryFindResource(key) is WpfBrush b
            ? b
            : (WpfBrush)System.Windows.SystemColors.ControlTextBrush.GetAsFrozen();
}
