using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using VeloTrans.App.Runtime;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Paths;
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
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public event Action? AssetsUpdated;

    public ModelManagerWindow(AppConfig config, bool isFirstRunOnboarding = false)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        InitializeComponent();

        if (isFirstRunOnboarding)
        {
            HeaderTitle.Text = "欢迎使用 VeloTrans";
            HeaderSubtitle.Text = "尚未检测到本地离线翻译模型。点击「一键下载全部缺失」即可自动配置（默认主站不通自动切换国内镜像，无需配置代理，支持断点续传）。";
        }

        string runtimeDir = Path.Combine(PathResolver.GetRuntimeBaseDirectory(), "runtime");
        DataDirText.Text = runtimeDir;
        DataDirText.ToolTip = runtimeDir;

        Closing += OnWindowClosing;
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        IReadOnlyList<ComponentStatus> statuses = RuntimeAssetManager.InspectStatus(_config);
        foreach (ComponentStatus status in statuses)
        {
            ApplyComponentStatus(status);
        }

        bool anyMissing = statuses.Any(s => !s.IsReady);
        DownloadAllButton.IsEnabled = !_isDownloading && anyMissing;
        DownloadAllButton.Content = anyMissing ? "一键下载全部缺失" : "全部组件已就绪";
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
        List<RuntimeComponentKind> missing = RuntimeAssetManager.InspectStatus(_config)
            .Where(s => !s.IsReady)
            .Select(s => s.Kind)
            .ToList();
        await RunDownloadAsync(missing);
    }

    private async void LlmActionButton_Click(object sender, RoutedEventArgs e)
        => await RunDownloadAsync([RuntimeComponentKind.Llm]);

    private async void TtsActionButton_Click(object sender, RoutedEventArgs e)
        => await RunDownloadAsync([RuntimeComponentKind.Tts]);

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
