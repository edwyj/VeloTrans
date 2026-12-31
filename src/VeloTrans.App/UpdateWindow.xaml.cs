using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using VeloTrans.App.Runtime;
using VeloTrans.Core.Paths;

namespace VeloTrans.App;

/// <summary>
/// 新版本提示与一键覆盖升级窗口（安装版支持下载后自动拉起安装包并退出当前进程；便携版引导打开发布页）。
/// </summary>
public partial class UpdateWindow : Window
{
    private readonly Version _currentVersion;
    private readonly ReleaseInfo _release;
    private readonly bool _canAutoInstall;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    /// <summary>安装包已启动，请求主程序优雅退出以允许覆盖升级。</summary>
    public Action? RequestAppExit { get; set; }

    public UpdateWindow(Version currentVersion, ReleaseInfo release)
    {
        _currentVersion = currentVersion ?? throw new ArgumentNullException(nameof(currentVersion));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _canAutoInstall = PathResolver.IsInstalledMode() && !string.IsNullOrWhiteSpace(_release.InstallerDownloadUrl);

        InitializeComponent();

        VersionBadgeText.Text = $"v{_currentVersion.ToString(3)} → v{_release.Version.ToString(3)}";
        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(_release.ReleaseNotes)
            ? "该版本未附带更新说明。"
            : _release.ReleaseNotes.Trim();

        if (_canAutoInstall)
        {
            string sizeNote = _release.InstallerSizeBytes is long bytes and > 0
                ? $"（约 {bytes / (1024.0 * 1024.0):F1} MB）"
                : string.Empty;
            ModeHintText.Text = $"将自动下载安装包{sizeNote}并覆盖升级，配置与已下载的离线模型都会保留。";
            PrimaryButton.Content = "下载并覆盖升级";
        }
        else
        {
            ModeHintText.Text = PathResolver.IsInstalledMode()
                ? "当前版本未附带自动安装包，请前往发布页手动下载。"
                : "当前为便携版，请前往发布页下载新版便携压缩包覆盖程序文件（配置与模型可保留）。";
            PrimaryButton.Content = "打开发布页下载";
        }

        Closing += OnWindowClosing;
    }

    private void OpenReleasePageButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppUpdateService.OpenReleasePage(_release.HtmlUrl);
        }
        catch (Exception ex)
        {
            ShowError($"无法打开浏览器：{ex.Message}");
        }
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }

        Close();
    }

    private async void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_canAutoInstall)
        {
            OpenReleasePageButton_Click(sender, e);
            return;
        }

        if (_isDownloading)
        {
            return;
        }

        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();
        PrimaryButton.IsEnabled = false;
        SecondaryButton.Content = "取消下载";
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStatusText.Text = "正在连接下载源…";
        ProgressStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
        ProgressPercentText.Text = "0%";
        DownloadProgressBar.Value = 0;

        var progress = new Progress<AssetDownloadProgress>(p =>
        {
            ProgressStatusText.Text = p.StatusText;
            ProgressPercentText.Text = $"{p.OverallPercent:0}%";
            DownloadProgressBar.Value = Math.Clamp(p.OverallPercent, 0, 100);
        });

        try
        {
            string installerPath = await AppUpdateService.DownloadInstallerAsync(
                _release,
                DownloadMirror.Auto,
                progress,
                _downloadCts.Token).ConfigureAwait(true);

            ProgressStatusText.Text = "下载完成，正在启动安装向导…";
            ProgressPercentText.Text = "100%";
            DownloadProgressBar.Value = 100;

            AppUpdateService.LaunchInstaller(installerPath);
            _isDownloading = false;
            Close();
            RequestAppExit?.Invoke();
        }
        catch (OperationCanceledException)
        {
            ProgressStatusText.Text = "已取消下载。";
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 更新下载失败：{ex}");
            ShowError($"下载失败：{ex.Message}");
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            _isDownloading = false;
            PrimaryButton.IsEnabled = true;
            SecondaryButton.Content = "稍后再说";
        }
    }

    private void ShowError(string message)
    {
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStatusText.Text = message;
        ProgressStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorBrush");
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _downloadCts?.Cancel();
    }
}
