namespace VeloTrans.Core.Paths;

/// <summary>
/// 相对资产路径（模型、llama-server.exe 等）与配置/数据目录解析。
/// 支持两种运行模式：
/// - 便携模式（默认）：程序目录存在 <c>portable.flag</c> 或不存在 <c>installed.flag</c>，
///   配置与 <c>runtime/</c> 位于程序目录（开发态可向上查找包含 <c>runtime/</c> 的仓库根目录）；
/// - 安装模式：程序目录存在 <c>installed.flag</c> 且不存在 <c>portable.flag</c>，
///   配置与下载的 <c>runtime/</c> 统一放在 <c>%LocalAppData%\VeloTrans</c>，覆盖升级不丢模型与配置。
/// </summary>
public static class PathResolver
{
    public const string PortableMarkerFileName = "portable.flag";
    public const string InstalledMarkerFileName = "installed.flag";

    private const string RuntimeDirectoryName = "runtime";
    private const string AppDataFolderName = "VeloTrans";

    /// <summary>判断当前是否以安装版模式运行（<c>portable.flag</c> 优先级高于 <c>installed.flag</c>）。</summary>
    public static bool IsInstalledMode(string? baseDir = null)
    {
        string root = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);
        if (File.Exists(Path.Combine(root, PortableMarkerFileName)))
        {
            return false;
        }

        return File.Exists(Path.Combine(root, InstalledMarkerFileName));
    }

    /// <summary>获取用户数据目录（安装模式为 <c>%LocalAppData%\VeloTrans</c>，便携模式为程序基目录）。</summary>
    public static string GetDataDirectory(string? baseDir = null, string? localAppDataOverride = null)
    {
        string root = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);
        if (IsInstalledMode(root))
        {
            string localAppData = localAppDataOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.GetFullPath(Path.Combine(localAppData, AppDataFolderName));
        }

        return root;
    }

    /// <summary>获取存放 <c>runtime/</c> 资产的根目录（安装模式指向数据目录，便携/开发态指向仓库或程序目录）。</summary>
    public static string GetRuntimeBaseDirectory(string? baseDir = null, string? localAppDataOverride = null)
    {
        string root = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);
        if (IsInstalledMode(root))
        {
            return GetDataDirectory(root, localAppDataOverride);
        }

        return FindRuntimeRoot(root) ?? root;
    }

    /// <summary>
    /// 解析路径。
    /// 绝对路径原样返回；
    /// 安装模式下优先查找 <c>%LocalAppData%\VeloTrans\relative</c>，其次程序基目录，未找到时返回数据目录下的目标路径；
    /// 便携/开发态先看 <c>baseDir/relative</c>，不存在则向上寻找包含 <c>runtime/</c> 的祖先目录，最后回退为 <c>baseDir/relative</c>。
    /// </summary>
    /// <param name="relativeOrAbsolutePath">相对或绝对路径（如 runtime/llama/llama-server.exe）。</param>
    /// <param name="baseDir">基准目录，null 时使用 <see cref="AppContext.BaseDirectory"/>。</param>
    /// <param name="localAppDataOverride">测试用：覆盖 <c>%LocalAppData%</c> 根目录。</param>
    public static string ResolvePath(
        string relativeOrAbsolutePath,
        string? baseDir = null,
        string? localAppDataOverride = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativeOrAbsolutePath);

        string root = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);

        if (Path.IsPathFullyQualified(relativeOrAbsolutePath))
        {
            return Path.GetFullPath(relativeOrAbsolutePath);
        }

        string direct = Path.GetFullPath(Path.Combine(root, relativeOrAbsolutePath));
        if (IsInstalledMode(root))
        {
            string dataDir = GetDataDirectory(root, localAppDataOverride);
            string inDataDir = Path.GetFullPath(Path.Combine(dataDir, relativeOrAbsolutePath));
            if (Exists(inDataDir))
            {
                return inDataDir;
            }

            if (Exists(direct))
            {
                return direct;
            }

            return inDataDir;
        }

        if (Exists(direct))
        {
            return direct;
        }

        string? runtimeRoot = FindRuntimeRoot(root);
        if (runtimeRoot is not null)
        {
            string resolved = Path.GetFullPath(Path.Combine(runtimeRoot, relativeOrAbsolutePath));
            return resolved;
        }

        return direct;
    }

    /// <summary>从 <paramref name="startDirectory"/> 向上寻找第一个包含 runtime 目录的祖先目录。</summary>
    public static string? FindRuntimeRoot(string startDirectory)
    {
        string? directory = Path.GetFullPath(startDirectory);
        while (directory is not null)
        {
            string runtimeDir = Path.Combine(directory, RuntimeDirectoryName);
            if (Directory.Exists(runtimeDir))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
