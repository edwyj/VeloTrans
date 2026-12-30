using Microsoft.Win32;
using System.Windows;
using Wpf = System.Windows;

namespace VeloTrans.App;

/// <summary>实际生效的主题。</summary>
public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>
/// 深浅色主题：按 <c>UiConfig.Theme</c>（System / Light / Dark）解析出实际主题，
/// 把对应色板字典合并进 <see cref="Application.Resources"/>（所有画刷均以 DynamicResource 引用），
/// 并在系统深浅色切换时自动跟随。浮窗与托盘菜单共用同一套应用级资源。
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static ResourceDictionary? s_dark;
    private static ResourceDictionary? s_light;

    private string _preference;
    private bool _forceNotify;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>实际主题已切换并应用到应用资源之后触发（UI 线程）。</summary>
    public event Action? ThemeChanged;

    public ThemeManager(string? preference)
    {
        _preference = preference?.Trim() ?? string.Empty;
        EffectiveTheme = ResolveEffectiveTheme(_preference, IsSystemUsingLightTheme());
    }

    /// <summary>配置的主题偏好：System / Light / Dark（无法识别的值按 System 处理）。</summary>
    public string Preference => _preference;

    /// <summary>当前实际生效的主题。</summary>
    public AppTheme EffectiveTheme { get; private set; }

    /// <summary>纯函数：按配置与系统深浅色解析实际主题。</summary>
    public static AppTheme ResolveEffectiveTheme(string? configuredTheme, bool systemUsesLightTheme)
    {
        switch (configuredTheme?.Trim().ToLowerInvariant())
        {
            case "light":
                return AppTheme.Light;
            case "dark":
                return AppTheme.Dark;
            default:
                return systemUsesLightTheme ? AppTheme.Light : AppTheme.Dark;
        }
    }

    /// <summary>系统「应用模式」是否为浅色（AppsUseLightTheme = 1）。读不到按浅色处理。</summary>
    public static bool IsSystemUsingLightTheme()
    {
        try
        {
            object? value = Registry.GetValue(PersonalizeKey, AppsUseLightThemeValue, defaultValue: 1);
            return value is not int int32 || int32 != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// 更新主题偏好（设置窗保存后调用），返回偏好是否变化。实际生效的主题由随后的 <see cref="Apply"/> 应用；
    /// 即使实际主题没变（如 Light → System 而系统正是浅色），Apply 也会触发一次 <see cref="ThemeChanged"/>。
    /// </summary>
    public bool SetPreference(string? preference)
    {
        string normalized = preference?.Trim() ?? string.Empty;
        if (string.Equals(normalized, _preference, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _preference = normalized;
        _forceNotify = true;

        // 只有 System 偏好才需要跟随系统切换。
        if (IsSystemPreference(normalized))
        {
            StartSystemTracking();
        }
        else if (_subscribed)
        {
            _subscribed = false;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        return true;
    }

    /// <summary>解析并应用当前主题；可重复调用。须在 UI 线程执行。</summary>
    public void Apply()
    {
        var app = Wpf.Application.Current;
        if (app is null || _disposed)
        {
            return;
        }

        AppTheme theme = ResolveEffectiveTheme(_preference, IsSystemUsingLightTheme());
        bool changed = theme != EffectiveTheme || _forceNotify;
        _forceNotify = false;
        EffectiveTheme = theme;

        ResourceDictionary palette = theme == AppTheme.Dark
            ? s_dark ??= Load("ThemeResources.Dark.xaml")
            : s_light ??= Load("ThemeResources.Light.xaml");

        System.Collections.ObjectModel.Collection<ResourceDictionary> merged = app.Resources.MergedDictionaries;
        if (merged.Count == 0)
        {
            merged.Add(palette);
        }
        else if (!ReferenceEquals(merged[0], palette))
        {
            // 只替换色板所在的第 0 项；DynamicResource 会随之整体失效并重新解析。
            merged[0] = palette;
        }

        if (changed)
        {
            ThemeChanged?.Invoke();
        }
    }

    /// <summary>开始监听系统主题变化（仅 System 偏好下生效）。</summary>
    public void StartSystemTracking()
    {
        if (_subscribed || _disposed || !IsSystemPreference(_preference))
        {
            return;
        }

        _subscribed = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>
    /// 让标准标题栏窗口的 DWM 深浅色模式跟随当前主题（含实时切换），窗口关闭时自动解绑。
    /// </summary>
    public void AttachTitleBar(Wpf.Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        void ApplyTitleBar()
        {
            if (_disposed)
            {
                return;
            }

            nint hwnd = new Wpf.Interop.WindowInteropHelper(window).Handle;
            if (hwnd != 0)
            {
                AppNative.SetImmersiveDarkMode(hwnd, EffectiveTheme == AppTheme.Dark);
            }
        }

        void OnSourceInitialized(object? sender, EventArgs e) => ApplyTitleBar();
        void OnClosed(object? sender, EventArgs e)
        {
            window.SourceInitialized -= OnSourceInitialized;
            window.Closed -= OnClosed;
            ThemeChanged -= ApplyTitleBar;
        }

        window.SourceInitialized += OnSourceInitialized;
        window.Closed += OnClosed;
        ThemeChanged += ApplyTitleBar;
        ApplyTitleBar();
    }

    private static bool IsSystemPreference(string preference)
        => ResolveEffectiveTheme(preference, true) != ResolveEffectiveTheme(preference, false);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_subscribed)
        {
            _subscribed = false;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        ThemeChanged = null;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // 系统事件来自线程池：切回 UI 线程再动应用资源。
        var app = Wpf.Application.Current;
        if (app is null || _disposed)
        {
            return;
        }

        _ = app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                Apply();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[VeloTrans] 主题切换失败（忽略）：{ex.Message}");
            }
        }));
    }

    private static ResourceDictionary Load(string fileName)
        => (ResourceDictionary)Wpf.Application.LoadComponent(new Uri($"/VeloTrans.App;component/{fileName}", UriKind.Relative));
}
