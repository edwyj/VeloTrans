using System.Text.Json;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Paths;
using Xunit;

namespace VeloTrans.Tests;

public class ConfigAndPathResolverTests
{
    private static string RepoRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory, "VeloTrans.sln")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        throw new InvalidOperationException("未能从测试输出目录向上定位仓库根目录。");
    }

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "velotrans-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------- 默认配置生成 ----------

    [Fact]
    public void DefaultConfig_MatchesExampleFile()
    {
        // 默认值必须与仓库根目录 config.example.json 的全部节与字段一致
        var example = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(Path.Combine(RepoRoot(), "config.example.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });

        Assert.NotNull(example);
        Assert.Equal(
            JsonSerializer.Serialize(example),
            JsonSerializer.Serialize(AppConfig.CreateDefault()));
    }

    [Fact]
    public void Load_MissingFile_NoExample_WritesDefaultConfig()
    {
        // 临时目录位于 %TEMP% 下，向上不会有 config.example.json
        string dir = TempDir();
        string path = Path.Combine(dir, "config.json");

        ConfigService service = ConfigService.Load(path);

        Assert.Equal(ConfigSource.Defaults, service.Source);
        Assert.True(File.Exists(path), "缺失 config.json 时应自动生成");
        Assert.Equal("Alt+D", service.Config.Hotkeys.SelectionTranslate);
        Assert.Equal(DeviceMode.Auto, service.Config.Llm.DeviceMode);
        Assert.Equal(2048, service.Config.Llm.MinFreeVramMb);

        // 重新加载应读取刚写出的文件
        ConfigService reloaded = ConfigService.Load(path);
        Assert.Equal(ConfigSource.ConfigFile, reloaded.Source);
        Assert.Equal("Alt+Space", reloaded.Config.Hotkeys.InputPopup);
    }

    [Fact]
    public void Load_MissingFile_UsesAncestorExampleFile()
    {
        string dir = TempDir();
        File.Copy(Path.Combine(RepoRoot(), "config.example.json"), Path.Combine(dir, "config.example.json"));
        string path = Path.Combine(dir, "sub", "deeper", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        ConfigService service = ConfigService.Load(path);

        Assert.Equal(ConfigSource.ExampleFile, service.Source);
        Assert.True(File.Exists(path));
        Assert.Equal("runtime/models/tts/kokoro-multi-lang-v1_1", service.Config.Tts.ModelDir);
    }

    // ---------- JSON 往返 ----------

    [Fact]
    public void Config_RoundTripsThroughJson()
    {
        string dir = TempDir();
        string path = Path.Combine(dir, "config.json");
        ConfigService service = ConfigService.Load(path);

        service.Config.Hotkeys.ScreenshotOcr = "Ctrl+Alt+O";
        service.Config.Llm.DeviceMode = DeviceMode.CpuOnly;
        service.Config.Llm.CpuThreads = 6;
        service.Config.Llm.Temperature = 0.3;
        service.Config.Tts.Speed = 1.25;
        service.Config.Tts.Volume = 0.65;
        service.Config.Tts.SpeakerId = 3;
        service.Config.Ocr.AutoMergeLines = false;
        service.Config.Ocr.IdleTimeoutSeconds = 120;
        service.Config.Ui.Theme = "Dark";
        service.Config.Ui.StartWithWindows = true;
        service.Config.Ui.AlwaysOnTop = true;
        service.Config.Ui.AutoCheckUpdates = true;
        service.Save();

        // 序列化约定：camelCase、枚举为字符串
        string json = File.ReadAllText(path);
        Assert.Contains("\"deviceMode\": \"CpuOnly\"", json);
        Assert.Contains("\"idleTimeoutSeconds\": 120", json);

        ConfigService reloaded = ConfigService.Load(path);
        Assert.Equal("Ctrl+Alt+O", reloaded.Config.Hotkeys.ScreenshotOcr);
        Assert.Equal(DeviceMode.CpuOnly, reloaded.Config.Llm.DeviceMode);
        Assert.Equal(6, reloaded.Config.Llm.CpuThreads);
        Assert.Equal(0.3, reloaded.Config.Llm.Temperature);
        Assert.Equal(1.25, reloaded.Config.Tts.Speed);
        Assert.Equal(0.65, reloaded.Config.Tts.Volume);
        Assert.Equal(3, reloaded.Config.Tts.SpeakerId);
        Assert.False(reloaded.Config.Ocr.AutoMergeLines);
        Assert.Equal(120, reloaded.Config.Ocr.IdleTimeoutSeconds);
        Assert.Equal("Dark", reloaded.Config.Ui.Theme);
        Assert.True(reloaded.Config.Ui.StartWithWindows);
        Assert.True(reloaded.Config.Ui.AlwaysOnTop);
        Assert.True(reloaded.Config.Ui.AutoCheckUpdates);
    }

    [Fact]
    public void Config_RoundTrip_PreservesEveryFieldOfExample()
    {
        string dir = TempDir();
        string path = Path.Combine(dir, "config.json");
        File.Copy(Path.Combine(RepoRoot(), "config.example.json"), Path.Combine(dir, "config.example.json"));

        ConfigService service = ConfigService.Load(path);
        service.Save();

        using JsonDocument expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "config.example.json")));
        using JsonDocument actual = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
            "默认配置写出后应与 config.example.json 逐字段一致");
    }

    [Fact]
    public async Task Save_IsThreadSafe_UnderConcurrentSaves()
    {
        string path = Path.Combine(TempDir(), "config.json");
        ConfigService service = ConfigService.Load(path);

        Task[] saves = Enumerable.Range(0, 32).Select(_ => Task.Run(() => service.Save())).ToArray();
        Task[] asyncSaves = Enumerable.Range(0, 32).Select(_ => Task.Run(() => service.SaveAsync())).ToArray();
        await Task.WhenAll(saves.Concat(asyncSaves));

        // 64 次并发保存后文件仍是完整合法的 JSON，且没有残留临时文件
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
        AppConfig reloaded = ConfigService.Load(path).Config;
        Assert.Equal("Alt+D", reloaded.Hotkeys.SelectionTranslate);
    }

    [Fact]
    public async Task Load_UnknownFieldAndMissingSection_DoNotThrow()
    {
        string dir = TempDir();
        string path = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(path, "{\"someFutureField\": 1, \"hotkeys\": {\"inputPopup\": \"Alt+I\"}}");

        ConfigService service = ConfigService.Load(path);

        Assert.Equal("Alt+I", service.Config.Hotkeys.InputPopup);
        Assert.Equal("RapidOcr", service.Config.Ocr.Engine);
        Assert.Equal(1.05, service.Config.Llm.RepeatPenalty);
    }

    [Fact]
    public void Load_DefaultPath_UsesBaseDirectory()
    {
        // 不传路径时基于 AppContext.BaseDirectory；写入该目录会污染输出目录，这里只验证不抛错与内容正确
        ConfigService service = ConfigService.Load();
        try
        {
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "config.json"), service.ConfigPath);
            Assert.Equal("Alt+S", service.Config.Hotkeys.ScreenshotOcr);
        }
        finally
        {
            // 开发态下它会从仓库根目录的 config.example.json 生成，清理掉以免留在 bin 之外
            if (service.Source != ConfigSource.ConfigFile)
            {
                File.Delete(service.ConfigPath);
            }
        }
    }

    // ---------- PathResolver ----------

    [Fact]
    public void ResolvePath_AbsolutePath_ReturnsUnchanged()
    {
        string absolute = Path.Combine(RepoRoot(), "runtime", "llama", "llama-server.exe");
        string unrelatedBase = Path.Combine(Path.GetTempPath(), "nowhere");

        Assert.Equal(absolute, PathResolver.ResolvePath(absolute));
        Assert.Equal(absolute, PathResolver.ResolvePath(absolute, unrelatedBase));
    }

    [Fact]
    public void ResolvePath_RelativeExistsInBaseDir_ReturnsDirectPath()
    {
        string baseDir = TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir, "assets"));
        File.WriteAllText(Path.Combine(baseDir, "a.txt"), "x");

        Assert.Equal(Path.Combine(baseDir, "a.txt"), PathResolver.ResolvePath("a.txt", baseDir));
        Assert.Equal(Path.Combine(baseDir, "assets"), PathResolver.ResolvePath("assets", baseDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ResolvePath_FromTestOutput_WalksUpToRepoRuntime()
    {
        // 测试输出目录位于仓库内（tests/VeloTrans.Tests/bin/...），本身没有 runtime/
        string baseDir = AppContext.BaseDirectory;
        string repoRoot = RepoRoot();
        Assert.False(Directory.Exists(Path.Combine(baseDir, "runtime")), "测试输出目录不应直接包含 runtime");

        string model = PathResolver.ResolvePath("runtime/models/llm/Hy-MT3-1.8B-Q4_K_M.gguf");
        string server = PathResolver.ResolvePath("runtime/llama/llama-server.exe");

        Assert.Equal(Path.Combine(repoRoot, "runtime", "models", "llm", "Hy-MT3-1.8B-Q4_K_M.gguf"), model);
        Assert.Equal(Path.Combine(repoRoot, "runtime", "llama", "llama-server.exe"), server);
        Assert.True(File.Exists(model));
        Assert.True(File.Exists(server));
    }

    [Fact]
    public void ResolvePath_NestedBaseDir_WalksUpToNearestRuntimeAncestor()
    {
        string root = TempDir();
        Directory.CreateDirectory(Path.Combine(root, "runtime", "llama"));
        Directory.CreateDirectory(Path.Combine(root, "runtime", "llama-extra"));

        // 根目录有 runtime/，但所需的 runtime/llama-extra 下没有文件：仍应定位到最近的 runtime 祖先
        string baseDir = Path.Combine(root, "src", "App", "bin", "Debug");
        Directory.CreateDirectory(baseDir);

        string resolved = PathResolver.ResolvePath("runtime/llama-extra/server.exe", baseDir);
        Assert.Equal(Path.Combine(root, "runtime", "llama-extra", "server.exe"), resolved);
    }

    [Fact]
    public void ResolvePath_NoRuntimeAncestor_FallsBackToBaseDir()
    {
        string baseDir = Path.Combine(TempDir(), "bin");
        Directory.CreateDirectory(baseDir);

        string resolved = PathResolver.ResolvePath(@"runtime\llama\llama-server.exe", baseDir);

        Assert.Equal(Path.Combine(baseDir, "runtime", "llama", "llama-server.exe"), resolved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ResolvePath_NullOrEmpty_Throws(string? input)
    {
        Assert.ThrowsAny<ArgumentException>(() => PathResolver.ResolvePath(input!));
    }

    [Fact]
    public void InstalledMode_MarkerFlags_PortableTakesPrecedence()
    {
        string dir = TempDir();
        Assert.False(PathResolver.IsInstalledMode(dir));

        File.WriteAllText(Path.Combine(dir, PathResolver.InstalledMarkerFileName), "");
        Assert.True(PathResolver.IsInstalledMode(dir));

        File.WriteAllText(Path.Combine(dir, PathResolver.PortableMarkerFileName), "");
        Assert.False(PathResolver.IsInstalledMode(dir));
    }

    [Fact]
    public void GetDataDirectory_InstalledVsPortable_ReturnsExpectedPaths()
    {
        string appDir = TempDir();
        string fakeLocalAppData = TempDir();

        Assert.Equal(Path.GetFullPath(appDir), PathResolver.GetDataDirectory(appDir, fakeLocalAppData));

        File.WriteAllText(Path.Combine(appDir, PathResolver.InstalledMarkerFileName), "");
        string expectedDataDir = Path.Combine(fakeLocalAppData, "VeloTrans");
        Assert.Equal(expectedDataDir, PathResolver.GetDataDirectory(appDir, fakeLocalAppData));
        Assert.Equal(expectedDataDir, PathResolver.GetRuntimeBaseDirectory(appDir, fakeLocalAppData));
    }

    [Fact]
    public void ResolvePath_InstalledMode_PrefersDataDirThenAppDir()
    {
        string appDir = TempDir();
        string fakeLocalAppData = TempDir();
        File.WriteAllText(Path.Combine(appDir, PathResolver.InstalledMarkerFileName), "");

        string expectedInData = Path.Combine(fakeLocalAppData, "VeloTrans", "runtime", "llama", "llama-server.exe");
        Assert.Equal(expectedInData, PathResolver.ResolvePath("runtime/llama/llama-server.exe", appDir, fakeLocalAppData));

        string inApp = Path.Combine(appDir, "runtime", "llama", "llama-server.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(inApp)!);
        File.WriteAllText(inApp, "app");
        Assert.Equal(inApp, PathResolver.ResolvePath("runtime/llama/llama-server.exe", appDir, fakeLocalAppData));

        Directory.CreateDirectory(Path.GetDirectoryName(expectedInData)!);
        File.WriteAllText(expectedInData, "data");
        Assert.Equal(expectedInData, PathResolver.ResolvePath("runtime/llama/llama-server.exe", appDir, fakeLocalAppData));
    }
}
