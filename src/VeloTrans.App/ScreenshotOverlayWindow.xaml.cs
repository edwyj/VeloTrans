using VeloTrans.Win32;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfInput = System.Windows.Input;

namespace VeloTrans.App;

/// <summary>截图框选完成后的结果：PNG 字节流 + 浮窗弹出锚点与工作区（DIP + 精确物理像素）。</summary>
public sealed record ScreenshotSelectionResult(
    byte[] PngBytes,
    double AnchorDipX,
    double AnchorDipY,
    WorkAreaDip WorkArea,
    PhysicalMonitorArea PhysicalAnchor);

/// <summary>
/// 全虚拟桌面冻结截图覆层：
/// - 在 <see cref="Wpf.Window.SourceInitialized"/> 中用 <c>SetWindowPos</c> 按物理像素铺满所有显示器；
/// - 拖拽起止点经 <see cref="Wpf.Media.Visual.PointToScreen"/> 换算为物理像素（PerMonitorV2 下跨异构 DPI 精确无偏）。
/// </summary>
public partial class ScreenshotOverlayWindow : Wpf.Window
{
    private const int MinSelectionPixels = 6;

    private readonly VirtualScreenCapture _capture;
    private bool _dragging;
    private Wpf.Point _startDip;
    private Wpf.Point _startScreenPx;

    public ScreenshotOverlayWindow(VirtualScreenCapture capture)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));

        InitializeComponent();

        ScreenImage.Source = ScreenCaptureHelper.ToBitmapSource(_capture);
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
    }

    /// <summary>框选成功时非 null；Esc / 右键 / 取消时为 null。</summary>
    public ScreenshotSelectionResult? Result { get; private set; }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        nint hwnd = new Wpf.Interop.WindowInteropHelper(this).Handle;
        ScreenCaptureHelper.SetWindowPhysicalBounds(hwnd, _capture.Bounds, activate: true);
    }

    private void OnLoaded(object sender, Wpf.RoutedEventArgs e)
    {
        UpdateFullMask();
        Activate();
        Focus();
    }

    private void OnSizeChanged(object sender, Wpf.SizeChangedEventArgs e) => UpdateFullMask();

    private void UpdateFullMask()
    {
        FullMaskRect.Rect = new Wpf.Rect(0, 0, Math.Max(0, RootGrid.ActualWidth), Math.Max(0, RootGrid.ActualHeight));
    }

    private void Root_KeyDown(object sender, WpfInput.KeyEventArgs e)
    {
        if (e.Key == WpfInput.Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
    }

    private void Root_MouseRightButtonUp(object sender, WpfInput.MouseButtonEventArgs e)
    {
        e.Handled = true;
        Cancel();
    }

    private void Root_MouseLeftButtonDown(object sender, WpfInput.MouseButtonEventArgs e)
    {
        _dragging = true;
        _startDip = e.GetPosition(RootGrid);
        _startScreenPx = RootGrid.PointToScreen(_startDip);
        RootGrid.CaptureMouse();
        UpdateSelectionVisual(_startDip, _startDip, 0, 0);
        e.Handled = true;
    }

    private void Root_MouseMove(object sender, WpfInput.MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Wpf.Point curDip = e.GetPosition(RootGrid);
        Wpf.Point curScreenPx = RootGrid.PointToScreen(curDip);
        PixelRect physical = ScreenCaptureHelper.ClampCropRect(
            ToRawPixelRect(_startScreenPx, curScreenPx),
            _capture.Bounds);

        UpdateSelectionVisual(_startDip, curDip, physical.Width, physical.Height);
    }

    private void Root_MouseLeftButtonUp(object sender, WpfInput.MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        RootGrid.ReleaseMouseCapture();

        Wpf.Point endDip = e.GetPosition(RootGrid);
        Wpf.Point endScreenPx = RootGrid.PointToScreen(endDip);
        PixelRect physical = ScreenCaptureHelper.ClampCropRect(
            ToRawPixelRect(_startScreenPx, endScreenPx),
            _capture.Bounds);

        if (physical.Width < MinSelectionPixels || physical.Height < MinSelectionPixels)
        {
            // 误点或选区过小：清除选区，允许重新拖拽。
            ResetSelectionVisual();
            return;
        }

        byte[] png = ScreenCaptureHelper.CropToPng(_capture, physical);
        if (png.Length == 0)
        {
            Cancel();
            return;
        }

        // 以选区右下角作为浮窗弹出锚点（跨显示器自动取该点所在显示器工作区）。
        int anchorPxX = physical.X + physical.Width;
        int anchorPxY = physical.Y + physical.Height;
        CursorWorkArea monitor = MonitorBoundsHelper.GetWorkAreaForPixel(anchorPxX, anchorPxY);
        PhysicalMonitorArea physicalAnchor = monitor.Physical
            ?? MonitorBoundsHelper.GetPhysicalWorkAreaForPixel(anchorPxX, anchorPxY);

        Result = new ScreenshotSelectionResult(png, monitor.Cursor.X, monitor.Cursor.Y, monitor.WorkArea, physicalAnchor);
        DialogResult = true;
        Close();
    }

    private void Cancel()
    {
        if (_dragging)
        {
            _dragging = false;
            RootGrid.ReleaseMouseCapture();
        }

        Result = null;
        DialogResult = false;
        Close();
    }

    private void UpdateSelectionVisual(Wpf.Point startDip, Wpf.Point endDip, int physWidth, int physHeight)
    {
        double left = Math.Min(startDip.X, endDip.X);
        double top = Math.Min(startDip.Y, endDip.Y);
        double width = Math.Abs(endDip.X - startDip.X);
        double height = Math.Abs(endDip.Y - startDip.Y);

        CutoutRect.Rect = new Wpf.Rect(left, top, width, height);

        WpfControls.Canvas.SetLeft(SelectionBorder, left);
        WpfControls.Canvas.SetTop(SelectionBorder, top);
        SelectionBorder.Width = width;
        SelectionBorder.Height = height;
        SelectionBorder.Visibility = width >= 1 && height >= 1 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;

        SizeBadgeText.Text = $"{physWidth} × {physHeight} px";
        double badgeTop = top >= 28 ? top - 26 : top + height + 6;
        WpfControls.Canvas.SetLeft(SizeBadge, left);
        WpfControls.Canvas.SetTop(SizeBadge, badgeTop);
        SizeBadge.Visibility = physWidth > 0 || physHeight > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    }

    private void ResetSelectionVisual()
    {
        CutoutRect.Rect = Wpf.Rect.Empty;
        SelectionBorder.Visibility = Wpf.Visibility.Collapsed;
        SizeBadge.Visibility = Wpf.Visibility.Collapsed;
    }

    private static PixelRect ToRawPixelRect(Wpf.Point startPx, Wpf.Point endPx)
    {
        int x1 = (int)Math.Round(startPx.X);
        int y1 = (int)Math.Round(startPx.Y);
        int x2 = (int)Math.Round(endPx.X);
        int y2 = (int)Math.Round(endPx.Y);
        return new PixelRect(x1, y1, x2 - x1, y2 - y1);
    }
}
