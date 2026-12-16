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
    private nint _iconHandle;
    private bool _disposed;

    /// <summary>请求打开翻译窗口（托盘双击 / 菜单项）。</summary>
    public event Action? OpenWindowRequested;

    public event Action<DeviceMode>? DeviceModeRequested;

    public event Action? ReleaseRequested;

    public event Action? ExitRequested;

    public TrayController(Wpf.Window placementTarget, DeviceMode currentMode)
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

        WpfControls.MenuItem openItem = new() { Header = "打开翻译窗口", InputGestureText = "Alt+Space" };
        openItem.Click += (_, _) => OpenWindowRequested?.Invoke();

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
                openItem,
                deviceModeItem,
                releaseItem,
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
            // 在鼠标位置弹出；点别处或选择菜单项后自动收起。
            if (!_menu.IsOpen)
            {
                _menu.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[VeloTrans] 托盘菜单弹出失败（忽略）：{ex.Message}");
        }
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
