using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using VeloTrans.Core;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WinForms = System.Windows.Forms;

namespace VeloTrans.App;

/// <summary>
/// 托盘常驻：程序内绘制的轻量图标、右键菜单（WPF ContextMenu，与浮窗共用应用级主题色板，深浅色自动跟随）、
/// 双击呼出浮窗、温和的气球提示。托盘菜单项的回调均在 UI 线程触发。
/// </summary>
internal sealed class TrayController : IDisposable
{
    private const string TrayText = "VeloTrans";

    private readonly Wpf.Window _placementTarget;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WpfControls.ContextMenu _menu;
    private readonly WpfControls.MenuItem _autoModeItem;
    private readonly WpfControls.MenuItem _cpuModeItem;
    private readonly WpfControls.MenuItem _openItem;
    private readonly WpfControls.MenuItem _selectionItem;
    private readonly WpfControls.MenuItem _ocrItem;
    private nint _iconHandle;
    private bool _disposed;
    // 右键菜单弹出前借它拿到前台权限的 1×1 全透明宿主窗（首次右键时才创建）。
    private Wpf.Window? _foregroundHost;

    /// <summary>请求打开翻译窗口（托盘双击 / 菜单项）。</summary>
    public event Action? OpenWindowRequested;

    /// <summary>请求执行划词翻译（与划词热键相同的动作）。</summary>
    public event Action? SelectionRequested;

    /// <summary>请求执行截图 OCR 翻译（与截图热键相同的动作）。</summary>
    public event Action? ScreenshotOcrRequested;

    /// <summary>请求打开离线模型管理窗。</summary>
    public event Action? ModelManagerRequested;

    /// <summary>请求打开设置窗。</summary>
    public event Action? SettingsRequested;

    public event Action<DeviceMode>? DeviceModeRequested;

    public event Action? ReleaseRequested;

    public event Action? ExitRequested;

    /// <param name="inputPopupHotkey">输入弹窗热键文本（菜单提示；空则不显示）。</param>
    /// <param name="selectionHotkey">划词翻译热键文本（菜单提示；空则不显示）。</param>
    /// <param name="screenshotOcrHotkey">截图 OCR 热键文本（菜单提示；空则不显示）。</param>
    public TrayController(
        Wpf.Window placementTarget,
        DeviceMode currentMode,
        string? inputPopupHotkey = null,
        string? selectionHotkey = null,
        string? screenshotOcrHotkey = null)
    {
        _placementTarget = placementTarget ?? throw new ArgumentNullException(nameof(placementTarget));

        _autoModeItem = CreateModeItem("自动 (GPU 优先)", DeviceMode.Auto, currentMode);
        _cpuModeItem = CreateModeItem("仅 CPU (-dev none)", DeviceMode.CpuOnly, currentMode);
        WpfControls.MenuItem deviceModeItem = new()
        {
            Header = "设备模式",
            Items =
            {
                _autoModeItem,
                _cpuModeItem,
            },
        };

        _openItem = new WpfControls.MenuItem { Header = "打开翻译窗口" };
        _openItem.Click += (_, _) => OpenWindowRequested?.Invoke();

        _selectionItem = new WpfControls.MenuItem { Header = "划词翻译" };
        _selectionItem.Click += (_, _) => SelectionRequested?.Invoke();

        _ocrItem = new WpfControls.MenuItem { Header = "截图 OCR 翻译" };
        _ocrItem.Click += (_, _) => ScreenshotOcrRequested?.Invoke();
        UpdateHotkeyHints(inputPopupHotkey, selectionHotkey, screenshotOcrHotkey);

        WpfControls.MenuItem modelsItem = new() { Header = "模型管理…" };
        modelsItem.Click += (_, _) => ModelManagerRequested?.Invoke();

        WpfControls.MenuItem settingsItem = new() { Header = "设置…" };
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();

        WpfControls.MenuItem releaseItem = new() { Header = "立即释放显存 / 模型" };
        releaseItem.Click += (_, _) => ReleaseRequested?.Invoke();

        WpfControls.MenuItem exitItem = new() { Header = "退出" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu = new WpfControls.ContextMenu
        {
            Placement = WpfControls.Primitives.PlacementMode.MousePoint,
            PlacementTarget = placementTarget,
            Items =
            {
                _openItem,
                _selectionItem,
                _ocrItem,
                new WpfControls.Separator(),
                deviceModeItem,
                releaseItem,
                new WpfControls.Separator(),
                modelsItem,
                settingsItem,
                new WpfControls.Separator(),
                exitItem,
            },
        };

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = TrayText,
            Icon = CreateTrayIcon(out _iconHandle),
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => OpenWindowRequested?.Invoke();
        _notifyIcon.MouseUp += OnNotifyIconMouseUp;
    }

    public bool IsDisposed => _disposed;

    /// <summary>同步托盘子菜单的勾选状态（初始或外部变更设备模式后调用）。</summary>
    public void SetDeviceMode(DeviceMode mode)
    {
        _autoModeItem.IsChecked = mode == DeviceMode.Auto;
        _cpuModeItem.IsChecked = mode == DeviceMode.CpuOnly;
    }

    /// <summary>同步托盘菜单里热键提示（设置窗保存后调用）。空字符串表示该热键已禁用，不显示提示。</summary>
    public void UpdateHotkeyHints(
        string? inputPopupHotkey,
        string? selectionHotkey,
        string? screenshotOcrHotkey = null)
    {
        _openItem.InputGestureText = inputPopupHotkey?.Trim() ?? string.Empty;
        _selectionItem.InputGestureText = selectionHotkey?.Trim() ?? string.Empty;
        _ocrItem.InputGestureText = screenshotOcrHotkey?.Trim() ?? string.Empty;
    }

    /// <summary>温和提示（如热键冲突）；不阻塞调用方。</summary>
    public void ShowBalloon(string title, string text, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Warning)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = text;
            _notifyIcon.BalloonTipIcon = icon;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[VeloTrans] 气球提示失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>隐藏并释放托盘图标与自绘图标句柄。可重复调用。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _menu.IsOpen = false;
            _notifyIcon.MouseUp -= OnNotifyIconMouseUp;
            _notifyIcon.Visible = false;
            _notifyIcon.Icon = null;
            _notifyIcon.Dispose();
            _foregroundHost?.Close();
            _foregroundHost = null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[VeloTrans] 托盘释放异常（忽略）：{ex.Message}");
        }
        finally
        {
            AppNative.DestroyIcon(_iconHandle);
            _iconHandle = 0;
        }
    }

    private void OnNotifyIconMouseUp(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button != WinForms.MouseButtons.Right)
        {
            return;
        }

        try
        {
            if (_menu.IsOpen)
            {
                return;
            }

            // 加固弹出：先让本进程持有前台窗口再打开菜单。否则由任务栏点击发起的 WPF ContextMenu 在
            // 点击桌面其他区域时可能不收起（弹窗失去前台时才自动关闭）。
            nint hwnd = GetMenuForegroundHandle();
            if (hwnd == 0 || !AppNative.SetForeground(hwnd))
            {
                System.Diagnostics.Trace.WriteLine("[VeloTrans] 托盘菜单弹出前未取得前台（忽略）");
            }

            // 在鼠标位置弹出；点别处或选择菜单项后自动收起。
            _menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[VeloTrans] 托盘菜单弹出失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>
    /// 弹出菜单前用于 SetForegroundWindow 的句柄：菜单自身仍持有窗口时用它，否则用隐藏宿主窗
    /// （实测隐藏窗口同样可以被设为前台，所以宿主窗从不显示）。
    /// 翻译浮窗常处于隐藏状态，且不应因右键托盘被意外激活，所以不借用它。
    /// </summary>
    private nint GetMenuForegroundHandle()
    {
        if (Wpf.Interop.HwndSource.FromVisual(_menu) is Wpf.Interop.HwndSource { IsDisposed: false } menuSource)
        {
            return menuSource.Handle;
        }

        // 懒创建：从不右键托盘的用户不付出这个窗口的代价。
        _foregroundHost ??= new Wpf.Window
        {
            Title = string.Empty,
            WindowStyle = Wpf.WindowStyle.None,
            ResizeMode = Wpf.ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = 1,
            Height = 1,
        };

        return new Wpf.Interop.WindowInteropHelper(_foregroundHost).EnsureHandle();
    }

    private WpfControls.MenuItem CreateModeItem(string header, DeviceMode mode, DeviceMode current)
    {
        WpfControls.MenuItem item = new()
        {
            Header = header,
            IsCheckable = true,
            IsChecked = mode == current,
        };
        item.Click += (_, _) =>
        {
            SetDeviceMode(mode);
            DeviceModeRequested?.Invoke(mode);
        };
        return item;
    }

    /// <summary>
    /// 程序内绘制极简图标：圆角方块 + 居中的 "V" 形折线（先 8 倍超采样再缩小，边缘平滑）。
    /// 不依赖外部 .ico 资源文件。
    /// </summary>
    private static Icon CreateTrayIcon(out nint iconHandle)
    {
        Size size = WinForms.SystemInformation.SmallIconSize;
        if (size.Width < 16 || size.Height < 16)
        {
            size = new Size(16, 16);
        }

        const int Scale = 8;
        using Bitmap large = new(size.Width * Scale, size.Height * Scale, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(large))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            RectangleF body = new(0.5f * Scale, 0.5f * Scale, size.Width * Scale - Scale, size.Height * Scale - Scale);
            using (GraphicsPath outline = Rounded(body, 4.5f * Scale))
            using (LinearGradientBrush fill = new(body, Color.FromArgb(255, 0x5B, 0x8D, 0xEF), Color.FromArgb(255, 0x8F, 0x6B, 0xF0), 35f))
            {
                g.FillPath(fill, outline);
            }

            // "V"：左上 → 底部中点 → 右上
            PointF a = new(body.Left + body.Width * 0.26f, body.Top + body.Height * 0.30f);
            PointF b = new(body.Left + body.Width * 0.50f, body.Top + body.Height * 0.72f);
            PointF c = new(body.Left + body.Width * 0.74f, a.Y);
            using Pen pen = new(Color.White, 2.1f * Scale)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(pen, [a, b, c]);
        }

        using Bitmap small = new(size.Width, size.Height, PixelFormat.Format32bppArgb);
        small.SetResolution(96f, 96f); // Icon.Size 取自位图分辨率，96dpi 时 1 位图像素 = 1 图标像素
        using (Graphics g = Graphics.FromImage(small))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using ImageAttributes attrs = new();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(large, new Rectangle(0, 0, size.Width, size.Height), 0, 0, large.Width, large.Height, GraphicsUnit.Pixel, attrs);
        }

        iconHandle = small.GetHicon();
        return Icon.FromHandle(iconHandle);
    }

    private static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        float d = radius * 2f;
        GraphicsPath path = new();
        path.AddArc(rect.Left, rect.Top, d, d, 180f, 90f);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270f, 90f);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
