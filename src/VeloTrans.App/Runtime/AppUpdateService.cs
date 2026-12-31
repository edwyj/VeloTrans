using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using VeloTrans.Core.Paths;

namespace VeloTrans.App.Runtime;

/// <summary>从 GitHub Release 解析出的新版本元数据。</summary>
public sealed record ReleaseInfo(
    string TagName,
    Version Version,
    string ReleaseNotes,
    string HtmlUrl,
    string? InstallerDownloadUrl,
    string? InstallerFileName,
    long? InstallerSizeBytes,
    string? PortableDownloadUrl,
    string? PortableFileName);

/// <summary>一次版本检测的结果。</summary>
public sealed record UpdateCheckResult(
    Version CurrentVersion,
    ReleaseInfo? LatestRelease,
    bool HasUpdate,
    string? Error = null);

/// <summary>
/// 新版本检测与安装版覆盖升级下载服务（默认由设置开关控制，未开启绝不发起任何外网请求）。
/// </summary>
public static class AppUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/edwyj/VeloTrans/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/edwyj/VeloTrans/releases";
    public const string TimestampFileName = "update-check.txt";

    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"VeloTrans/{GetCurrentVersion().ToString(3)}");
        return client;
    }

    /// <summary>读取当前程序集的三段语义版本号（默认回退 0.1.0）。</summary>
    public static Version GetCurrentVersion()
    {
        Version? raw = Assembly.GetEntryAssembly()?.GetName().Version
            ?? typeof(AppUpdateService).Assembly.GetName().Version;
        if (raw is null)
        {
            return new Version(0, 1, 0);
        }

        return NormalizeVersion(raw);
    }

    /// <summary>将版本标签（如 <c>v0.2.0</c>、<c>V1.0.0-beta.1</c>、<c>0.3</c>）解析为三段 <see cref="Version"/>。</summary>
    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        string cleaned = tag.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        int suffixIndex = cleaned.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            cleaned = cleaned[..suffixIndex];
        }

        if (cleaned.Length == 0 || !Version.TryParse(cleaned, out Version? parsed) || parsed is null)
        {
            return false;
        }

        version = NormalizeVersion(parsed);
        return true;
    }

    /// <summary>按三段语义版本号判断 <paramref name="candidate"/> 是否严格高于 <paramref name="current"/>。</summary>
    public static bool IsNewerVersion(Version current, Version candidate)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(candidate);
        return NormalizeVersion(candidate) > NormalizeVersion(current);
    }

    /// <summary>解析 GitHub Releases Latest API 返回的 JSON。</summary>
    public static ReleaseInfo ParseLatestReleaseJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Release 响应格式无效。");
        }

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl)
            ? tagEl.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        if (!TryParseTagVersion(tagName, out Version version))
        {
            throw new InvalidDataException($"无法解析发布版本号：{tagName}");
        }

        string releaseNotes = root.TryGetProperty("body", out JsonElement bodyEl)
            ? bodyEl.GetString() ?? string.Empty
            : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement htmlEl) && !string.IsNullOrWhiteSpace(htmlEl.GetString())
            ? htmlEl.GetString()!
            : ReleasesPageUrl;

        string? installerUrl = null;
        string? installerName = null;
        long? installerSize = null;
        string? portableUrl = null;
        string? portableName = null;

        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object
                    || !asset.TryGetProperty("name", out JsonElement nameEl)
                    || !asset.TryGetProperty("browser_download_url", out JsonElement urlEl))
                {
                    continue;
                }

                string? name = nameEl.GetString();
                string? url = urlEl.GetString();
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                if (installerUrl is null
                    && name.StartsWith("VeloTrans-Setup-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    installerUrl = url;
                    installerName = name;
                    if (asset.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long bytes) && bytes > 0)
                    {
                        installerSize = bytes;
                    }
                }
                else if (portableUrl is null
                    && name.Contains("portable", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    portableUrl = url;
                    portableName = name;
                }
            }
        }

        return new ReleaseInfo(
            tagName,
            version,
            releaseNotes,
            htmlUrl,
            installerUrl,
            installerName,
            installerSize,
            portableUrl,
            portableName);
    }

    /// <summary>判断是否已到达下一次自动检查时间。</summary>
    public static bool ShouldRunAutoCheck(
        DateTimeOffset nowUtc,
        DateTimeOffset? lastCheckedUtc,
        TimeSpan? interval = null)
    {
        if (lastCheckedUtc is null)
        {
            return true;
        }

        TimeSpan effective = interval ?? AutoCheckInterval;
        return nowUtc - lastCheckedUtc.Value >= effective;
    }

    /// <summary>读取上次自动检查的 UTC 时间戳（不存在或损坏时返回 null）。</summary>
    public static DateTimeOffset? ReadLastCheckTimestamp(string? dataDir = null)
    {
        try
        {
            string path = Path.Combine(dataDir ?? PathResolver.GetDataDirectory(), TimestampFileName);
            if (!File.Exists(path))
            {
                return null;
            }

            string text = File.ReadAllText(path).Trim();
            return DateTimeOffset.TryParseExact(
                text,
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed)
                ? parsed
                : null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 读取更新检查时间戳失败（忽略）：{ex.Message}");
            return null;
        }
    }

    /// <summary>记录本次自动检查的 UTC 时间戳（静默容错）。</summary>
    public static void RecordLastCheckTimestamp(DateTimeOffset nowUtc, string? dataDir = null)
    {
        try
        {
            string dir = dataDir ?? PathResolver.GetDataDirectory();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, TimestampFileName);
            File.WriteAllText(path, nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 写入更新检查时间戳失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>检查 GitHub Releases 上是否存在更高版本。不会抛出未处理的网络或解析异常。</summary>
    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        Version? currentVersion = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        Version current = NormalizeVersion(currentVersion ?? GetCurrentVersion());
        HttpClient client = httpClient ?? Http;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ApiTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            if (request.Headers.UserAgent.Count == 0 && client.DefaultRequestHeaders.UserAgent.Count == 0)
            {
                request.Headers.UserAgent.ParseAdd($"VeloTrans/{current.ToString(3)}");
            }

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // 仓库尚未发布首个 GitHub Release：视为暂无更新。
                return new UpdateCheckResult(current, null, HasUpdate: false, Error: null);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(current, null, HasUpdate: false, Error: $"检查更新失败（HTTP {(int)response.StatusCode}）");
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            ReleaseInfo release = ParseLatestReleaseJson(json);
            bool hasUpdate = IsNewerVersion(current, release.Version);
            return new UpdateCheckResult(current, release, hasUpdate, Error: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(current, null, HasUpdate: false, Error: "检查更新超时，请稍后重试");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(current, null, HasUpdate: false, Error: $"检查更新失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 下载新版安装包（支持 GitHub 直连与 gh-proxy.com 自动故障转移及断点续传），
    /// 并校验 PE 文件头（MZ）以防误执行错误页或损坏文件。
    /// </summary>
    public static async Task<string> DownloadInstallerAsync(
        ReleaseInfo release,
        DownloadMirror mirror,
        IProgress<AssetDownloadProgress>? progress,
        CancellationToken ct,
        HttpClient? httpClient = null,
        string? targetDir = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerFileName))
        {
            throw new InvalidOperationException("该版本未提供 Windows 安装包下载链接。");
        }

        string dir = targetDir ?? Path.Combine(Path.GetTempPath(), "VeloTrans-Updates");
        Directory.CreateDirectory(dir);
        string destPath = Path.Combine(dir, release.InstallerFileName);

        IReadOnlyList<string> candidates = RuntimeAssetManager.BuildGitHubAssetUrls(release.InstallerDownloadUrl, mirror);
        await RuntimeAssetManager.DownloadFromCandidatesAsync(
            candidates,
            destPath,
            RuntimeComponentKind.Llm,
            progress,
            basePct: 0,
            spanPct: 100,
            ct,
            httpClient).ConfigureAwait(false);

        if (!IsValidPeExecutable(destPath))
        {
            try
            {
                File.Delete(destPath);
            }
            catch
            {
            }

            throw new InvalidDataException("下载的安装包文件头无效（非 PE 可执行文件），已自动清理。");
        }

        return destPath;
    }

    /// <summary>启动下载好的安装包（由 Inno Setup 执行覆盖升级）。</summary>
    public static void LaunchInstaller(string installerPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installerPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = installerPath,
            UseShellExecute = true,
        });
    }

    /// <summary>用系统默认浏览器打开 GitHub Release 页面。</summary>
    public static void OpenReleasePage(string url)
    {
        string target = string.IsNullOrWhiteSpace(url) ? ReleasesPageUrl : url;
        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true,
        });
    }

    private static Version NormalizeVersion(Version version)
        => new(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build));

    private static bool IsValidPeExecutable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 2)
            {
                return false;
            }

            using FileStream fs = File.OpenRead(path);
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            return b0 == 0x4D && b1 == 0x5A; // 'M', 'Z'
        }
        catch
        {
            return false;
        }
    }
}
