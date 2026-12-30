using System.Text.Json;
using System.Text.Json.Serialization;
using VeloTrans.Core.Paths;

namespace VeloTrans.Core.Configuration;

/// <summary>
/// config.json 的读写服务（便携模式与主程序同目录，安装模式位于 <c>%LocalAppData%\VeloTrans</c>）。
/// 加载时若目标文件不存在：优先从相邻/上级目录或程序目录的 config.example.json 读取，否则使用默认 <see cref="AppConfig"/>；两种情况都会自动写出 config.json。
/// </summary>
public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 枚举成员名保持原样（Auto / CpuOnly），与 config.example.json 的写法一致；属性名才是 camelCase。
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
        // 用户手改 config.json 新增的未知字段不能导致启动失败
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>向上查找 config.example.json 的最大层数。</summary>
    private const int MaxAncestorLookup = 8;

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>config.json 的完整路径。</summary>
    public string ConfigPath { get; }

    /// <summary>加载时实际采用的来源。</summary>
    public ConfigSource Source { get; private set; }

    /// <summary>当前配置。修改后调用 <see cref="Save"/> 持久化。</summary>
    public AppConfig Config { get; private set; }

    private ConfigService(string configPath, AppConfig config, ConfigSource source)
    {
        ConfigPath = configPath;
        Config = config;
        Source = source;
    }

    /// <summary>
    /// 加载配置。<paramref name="path"/> 为 null 时自动选择便携目录或安装数据目录（<see cref="PathResolver.GetDataDirectory"/>）下的 <c>config.json</c>。
    /// 文件不存在时会自动生成并写出默认 config.json。
    /// </summary>
    public static ConfigService Load(string? path = null)
    {
        path = Path.GetFullPath(path ?? Path.Combine(PathResolver.GetDataDirectory(), "config.json"));
        string directory = Path.GetDirectoryName(path)!;

        if (File.Exists(path))
        {
            AppConfig loaded = ReadFile(path);
            return new ConfigService(path, Normalize(loaded), ConfigSource.ConfigFile);
        }

        AppConfig config = AppConfig.CreateDefault();
        ConfigSource source = ConfigSource.Defaults;
        string? examplePath = FindExampleConfig(directory);
        if (examplePath is null)
        {
            string appDirExample = Path.Combine(AppContext.BaseDirectory, "config.example.json");
            if (File.Exists(appDirExample))
            {
                examplePath = appDirExample;
            }
        }

        if (examplePath is not null)
        {
            config = ReadFile(examplePath);
            source = ConfigSource.ExampleFile;
        }

        var service = new ConfigService(path, config, source);
        service.Save();
        return service;
    }

    /// <summary>线程安全保存到 <see cref="ConfigPath"/>（先写临时文件再原子替换）。</summary>
    public void Save()
    {
        _saveGate.Wait();
        try
        {
            WriteFile(ConfigPath, Config);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary><see cref="Save"/> 的异步版本。</summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteFileAsync(ConfigPath, Config, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static AppConfig Normalize(AppConfig config)
    {
        // 旧版/手写 config.json 可能缺少某一节，补齐默认值避免后续 NRE
        config.Hotkeys ??= new HotkeysConfig();
        config.Llm ??= new LlmConfig();
        config.Tts ??= new TtsConfig();
        config.Ocr ??= new OcrConfig();
        config.Ui ??= new UiConfig();
        return config;
    }

    private static AppConfig ReadFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Normalize(JsonSerializer.Deserialize<AppConfig>(stream, JsonOptions)
                         ?? AppConfig.CreateDefault());
    }

    private static void WriteFile(string path, AppConfig config)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        string tempPath = path + ".tmp";
        using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, config, JsonOptions);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static async Task WriteFileAsync(string path, AppConfig config, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        string tempPath = path + ".tmp";
        await using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, config, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>从配置文件所在目录向上逐级查找 config.example.json。</summary>
    internal static string? FindExampleConfig(string startDirectory)
    {
        string? directory = startDirectory;
        for (int i = 0; directory is not null && i < MaxAncestorLookup; i++)
        {
            string candidate = Path.Combine(directory, "config.example.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }
}

/// <summary>配置内容的来源。</summary>
public enum ConfigSource
{
    /// <summary>已有的 config.json。</summary>
    ConfigFile = 0,
    /// <summary>向上找到的 config.example.json（已复制写出为 config.json）。</summary>
    ExampleFile = 1,
    /// <summary>内置默认值（已写出为 config.json）。</summary>
    Defaults = 2,
}
