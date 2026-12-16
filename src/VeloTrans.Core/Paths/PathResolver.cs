namespace VeloTrans.Core.Paths;

/// <summary>
/// 相对资产路径（模型、llama-server.exe 等）解析。
/// 相对路径优先基于程序基目录；开发态（bin/Debug/...）向上找到包含 runtime/ 的仓库根目录再拼接。
/// </summary>
public static class PathResolver
{
    private const string RuntimeDirectoryName = "runtime";

    /// <summary>
    /// 解析路径。
    /// 绝对路径原样返回；相对路径先看 <c>baseDir/relative</c> 是否存在，
    /// 不存在则从 baseDir 向上寻找包含 runtime 目录的祖先目录并拼接返回，找不到则回退为基于 baseDir 的绝对路径。
    /// </summary>
    /// <param name="relativeOrAbsolutePath">相对或绝对路径（如 runtime/llama/llama-server.exe）。</param>
    /// <param name="baseDir">基准目录，null 时使用 <see cref="AppContext.BaseDirectory"/>。</param>
    public static string ResolvePath(string relativeOrAbsolutePath, string? baseDir = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativeOrAbsolutePath);

        string root = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);

        if (Path.IsPathFullyQualified(relativeOrAbsolutePath))
        {
            return Path.GetFullPath(relativeOrAbsolutePath);
        }

        string direct = Path.GetFullPath(Path.Combine(root, relativeOrAbsolutePath));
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
