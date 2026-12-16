using System.Diagnostics;
using Microsoft.Win32;

namespace VeloTrans.App;

/// <summary>
/// 开机自启：读写 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>（无需管理员权限）。
/// 注册表读写失败一律记录 Trace 并转成可展示的异常，不让应用崩溃。
/// </summary>
public static class StartupManager
{
    /// <summary>当前用户的开机自启注册表位置。</summary>
    public const string RunKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Run 键下的值名。</summary>
    public const string DefaultValueName = "VeloTrans";

    /// <summary>Run 值应写入的命令行：路径含空白时加双引号，已加引号的不重复加。</summary>
    public static string BuildRunCommand(string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        string path = exePath.Trim();

        bool quoted = path.Length >= 2 && path[0] == '"' && path[^1] == '"';
        return quoted || !path.Any(char.IsWhiteSpace)
            ? path
            : "\"" + path + "\"";
    }

    /// <summary>开机自启是否已启用（值不存在即未启用）。</summary>
    public static bool IsEnabled(string valueName = DefaultValueName)
    {
        try
        {
            return Registry.GetValue(RunKey, valueName, defaultValue: null) is not null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 读取开机自启状态失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 启用（写入当前程序路径）或禁用（删除值）开机自启。<paramref name="exePath"/> 默认取当前进程主模块路径。
    /// 失败时抛出 <see cref="InvalidOperationException"/>（内含原始异常），由调用方展示。
    /// </summary>
    public static void SetEnabled(bool enabled, string? exePath = null)
    {
        try
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (run is null)
            {
                throw new InvalidOperationException("无法打开注册表 Run 项");
            }

            if (enabled)
            {
                string path = exePath ?? Environment.ProcessPath
                    ?? throw new InvalidOperationException("无法确定程序路径，请手动指定 exePath");
                run.SetValue(DefaultValueName, BuildRunCommand(path), RegistryValueKind.String);
            }
            else
            {
                run.DeleteValue(DefaultValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            Trace.WriteLine($"[VeloTrans] 设置开机自启失败：{ex}");
            throw new InvalidOperationException(ex.Message, ex);
        }
    }
}
