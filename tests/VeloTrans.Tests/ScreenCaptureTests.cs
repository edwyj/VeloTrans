using VeloTrans.Win32;
using Xunit;

namespace VeloTrans.Tests;

public class ScreenCaptureTests
{
    [Fact]
    public void ClampCropRect_NormalAndInvertedDrag_NormalizedCorrectly()
    {
        var bounds = new PixelRect(0, 0, 1920, 1080);

        Assert.Equal(
            new PixelRect(100, 200, 300, 400),
            ScreenCaptureHelper.ClampCropRect(new PixelRect(100, 200, 300, 400), bounds));

        Assert.Equal(
            new PixelRect(100, 200, 300, 400),
            ScreenCaptureHelper.ClampCropRect(new PixelRect(400, 600, -300, -400), bounds));
    }

    [Fact]
    public void ClampCropRect_NegativeMultiMonitorCoordinates_ClampedProperly()
    {
        // 左副屏 (-1920, 0) + 主屏 (0, 0)
        var virtualBounds = new PixelRect(-1920, 0, 3840, 1080);

        Assert.Equal(
            new PixelRect(-1000, 100, 1200, 500),
            ScreenCaptureHelper.ClampCropRect(new PixelRect(-1000, 100, 1200, 500), virtualBounds));

        Assert.Equal(
            new PixelRect(-1920, 0, 420, 1080),
            ScreenCaptureHelper.ClampCropRect(new PixelRect(-2200, -50, 700, 1500), virtualBounds));
    }

    [Fact]
    public void ClampCropRect_OutsideBoundsOrEmpty_ReturnsZeroSize()
    {
        var bounds = new PixelRect(0, 0, 1920, 1080);

        PixelRect outside = ScreenCaptureHelper.ClampCropRect(new PixelRect(2000, 2000, 100, 100), bounds);
        Assert.Equal(0, outside.Width);
        Assert.Equal(0, outside.Height);

        PixelRect zero = ScreenCaptureHelper.ClampCropRect(new PixelRect(100, 100, 0, 50), bounds);
        Assert.Equal(0, zero.Width);
    }

    [Fact]
    public void CaptureVirtualScreenAndCropToPng_ReturnsValidPngAndReleasesHandles()
    {
        for (int i = 0; i < 2; i++)
        {
            VirtualScreenCapture capture = ScreenCaptureHelper.CaptureVirtualScreen();
            Assert.True(capture.Bounds.Width > 0);
            Assert.True(capture.Bounds.Height > 0);

            int cropW = Math.Min(120, capture.Bounds.Width);
            int cropH = Math.Min(80, capture.Bounds.Height);
            byte[] png = ScreenCaptureHelper.CropToPng(
                capture,
                new PixelRect(capture.Bounds.X, capture.Bounds.Y, cropW, cropH));

            Assert.True(png.Length > 24);
            // PNG 魔数: 89 50 4E 47 0D 0A 1A 0A
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        }
    }
}
