using System.Net;
using System.Net.Http;
using System.Text;
using VeloTrans.App.Runtime;
using Xunit;

namespace VeloTrans.Tests;

public class AppUpdateServiceTests
{
    [Theory]
    [InlineData("v0.1.0", 0, 1, 0)]
    [InlineData("0.2.1", 0, 2, 1)]
    [InlineData("V1.0.0-beta.1", 1, 0, 0)]
    [InlineData("v0.2", 0, 2, 0)]
    [InlineData("v1.2.3+build45", 1, 2, 3)]
    public void TryParseTagVersion_ValidTags_ReturnsNormalizedThreePartVersion(string tag, int major, int minor, int build)
    {
        Assert.True(AppUpdateService.TryParseTagVersion(tag, out Version version));
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("latest")]
    [InlineData("v-beta")]
    public void TryParseTagVersion_InvalidTags_ReturnsFalse(string? tag)
    {
        Assert.False(AppUpdateService.TryParseTagVersion(tag, out _));
    }

    [Fact]
    public void IsNewerVersion_ComparesThreePartSemanticVersion()
    {
        Assert.True(AppUpdateService.IsNewerVersion(new Version(0, 1, 0), new Version(0, 1, 1)));
        Assert.True(AppUpdateService.IsNewerVersion(new Version(0, 1, 9), new Version(0, 2, 0)));
        Assert.False(AppUpdateService.IsNewerVersion(new Version(0, 1, 0), new Version(0, 1, 0)));
        Assert.False(AppUpdateService.IsNewerVersion(new Version(0, 2, 0), new Version(0, 1, 9)));
        Assert.False(AppUpdateService.IsNewerVersion(new Version(0, 1, 0, 0), new Version(0, 1, 0)));
    }

    [Fact]
    public void ParseLatestReleaseJson_ExtractsVersionNotesAndAssets()
    {
        const string json = """
            {
              "tag_name": "v0.2.0",
              "html_url": "https://github.com/edwyj/VeloTrans/releases/tag/v0.2.0",
              "body": "### 更新内容\n- 修复 GPU 切换问题",
              "assets": [
                {
                  "name": "VeloTrans-Setup-0.2.0-x64.exe",
                  "browser_download_url": "https://github.com/edwyj/VeloTrans/releases/download/v0.2.0/VeloTrans-Setup-0.2.0-x64.exe",
                  "size": 65735652
                },
                {
                  "name": "VeloTrans-0.2.0-win-x64-portable.zip",
                  "browser_download_url": "https://github.com/edwyj/VeloTrans/releases/download/v0.2.0/VeloTrans-0.2.0-win-x64-portable.zip",
                  "size": 94720653
                }
              ]
            }
            """;

        ReleaseInfo info = AppUpdateService.ParseLatestReleaseJson(json);

        Assert.Equal("v0.2.0", info.TagName);
        Assert.Equal(new Version(0, 2, 0), info.Version);
        Assert.Contains("修复 GPU 切换问题", info.ReleaseNotes);
        Assert.Equal("VeloTrans-Setup-0.2.0-x64.exe", info.InstallerFileName);
        Assert.Equal(65735652, info.InstallerSizeBytes);
        Assert.EndsWith("VeloTrans-Setup-0.2.0-x64.exe", info.InstallerDownloadUrl);
        Assert.Equal("VeloTrans-0.2.0-win-x64-portable.zip", info.PortableFileName);
        Assert.EndsWith("VeloTrans-0.2.0-win-x64-portable.zip", info.PortableDownloadUrl);
    }

    [Fact]
    public void ShouldRunAutoCheck_RespectsInterval()
    {
        DateTimeOffset now = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);

        Assert.True(AppUpdateService.ShouldRunAutoCheck(now, null));
        Assert.False(AppUpdateService.ShouldRunAutoCheck(now, now.AddHours(-12)));
        Assert.True(AppUpdateService.ShouldRunAutoCheck(now, now.AddHours(-25)));
    }

    [Fact]
    public void Timestamp_RoundTripsThroughDataDir()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"velotrans-upd-ts-{Guid.NewGuid():N}");
        try
        {
            Assert.Null(AppUpdateService.ReadLastCheckTimestamp(tempDir));

            DateTimeOffset now = new(2026, 12, 31, 9, 30, 0, TimeSpan.Zero);
            AppUpdateService.RecordLastCheckTimestamp(now, tempDir);
            DateTimeOffset? loaded = AppUpdateService.ReadLastCheckTimestamp(tempDir);

            Assert.NotNull(loaded);
            Assert.Equal(now, loaded.Value);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CheckForUpdateAsync_HandlesUpdateUpToDateNotFoundAndError()
    {
        // 1. 有新版本
        using var newerClient = new HttpClient(new StubHandler(_ =>
            JsonResponse("""{"tag_name":"v0.2.0","html_url":"https://example.com/r","body":"notes","assets":[]}""")));
        UpdateCheckResult newer = await AppUpdateService.CheckForUpdateAsync(new Version(0, 1, 0), newerClient);
        Assert.True(newer.HasUpdate);
        Assert.Null(newer.Error);
        Assert.Equal(new Version(0, 2, 0), newer.LatestRelease!.Version);

        // 2. 已是最新
        using var sameClient = new HttpClient(new StubHandler(_ =>
            JsonResponse("""{"tag_name":"v0.1.0","html_url":"https://example.com/r","body":"","assets":[]}""")));
        UpdateCheckResult same = await AppUpdateService.CheckForUpdateAsync(new Version(0, 1, 0), sameClient);
        Assert.False(same.HasUpdate);
        Assert.Null(same.Error);

        // 3. 404（尚未发布首个 Release）
        using var notFoundClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        UpdateCheckResult notFound = await AppUpdateService.CheckForUpdateAsync(new Version(0, 1, 0), notFoundClient);
        Assert.False(notFound.HasUpdate);
        Assert.Null(notFound.Error);

        // 4. 网络错误
        using var failClient = new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline")));
        UpdateCheckResult fail = await AppUpdateService.CheckForUpdateAsync(new Version(0, 1, 0), failClient);
        Assert.False(fail.HasUpdate);
        Assert.False(string.IsNullOrEmpty(fail.Error));
    }

    [Fact]
    public async Task DownloadInstallerAsync_FallsBackToMirrorAndValidatesPeHeader()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"velotrans-upd-dl-{Guid.NewGuid():N}");
        var release = new ReleaseInfo(
            "v0.2.0",
            new Version(0, 2, 0),
            "notes",
            AppUpdateService.ReleasesPageUrl,
            "https://github.com/edwyj/VeloTrans/releases/download/v0.2.0/VeloTrans-Setup-0.2.0-x64.exe",
            "VeloTrans-Setup-0.2.0-x64.exe",
            null,
            null,
            null);

        try
        {
            byte[] fakeExe = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];
            using var fallbackClient = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.Host == "gh-proxy.com")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(fakeExe),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }));

            string savedPath = await AppUpdateService.DownloadInstallerAsync(
                release, DownloadMirror.Auto, progress: null, CancellationToken.None, fallbackClient, tempDir);
            Assert.True(File.Exists(savedPath));
            Assert.Equal(fakeExe, await File.ReadAllBytesAsync(savedPath));

            // 非 PE 文件头应被拒绝并删除
            string badDir = Path.Combine(tempDir, "bad");
            using var badClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("not-an-exe"u8.ToArray()),
            }));
            await Assert.ThrowsAsync<InvalidDataException>(() => AppUpdateService.DownloadInstallerAsync(
                release, DownloadMirror.Auto, progress: null, CancellationToken.None, badClient, badDir));
            Assert.False(File.Exists(Path.Combine(badDir, release.InstallerFileName!)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
