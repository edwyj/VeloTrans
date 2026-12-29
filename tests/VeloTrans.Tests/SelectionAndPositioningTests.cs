using System.Runtime.InteropServices;
using VeloTrans.App;
using VeloTrans.Win32;
using Xunit;

namespace VeloTrans.Tests;

/// <summary>M2-1：SendInput 结构体大小、光标旁浮窗防越界定位（含多屏负坐标）、主题解析。</summary>
public class SelectionAndPositioningTests
{
    private const double PopupW = 444;
    private const double PopupH = 320;

    // ------------------------------------------------------------------ INPUT

    [Fact]
    public void Input_Struct_IsExactly40Bytes_OnX64()
    {
        Assert.Equal(40, Marshal.SizeOf<INPUT>());
        Assert.Equal(40, INPUT.Size);
        Assert.Equal(40, INPUT.NativeSize);
        Assert.Equal(24, Marshal.SizeOf<INPUTUNION>());
        Assert.Equal(24, Marshal.SizeOf<MOUSEINPUT>());
        Assert.Equal(24, Marshal.SizeOf<KEYBDINPUT>());
        Assert.Equal(8, Marshal.SizeOf<HARDWAREINPUT>());
    }

    [Fact]
    public void Input_UnionMembers_ShareOffsetZero()
    {
        Assert.Equal(8, Marshal.OffsetOf<INPUT>(nameof(INPUT.u)));
        Assert.Equal(0, Marshal.OffsetOf<INPUTUNION>("mi"));
        Assert.Equal(0, Marshal.OffsetOf<INPUTUNION>("ki"));
        Assert.Equal(0, Marshal.OffsetOf<INPUTUNION>("hi"));
    }

    // ------------------------------------------------------------------ ClampPopupPosition

    [Fact]
    public void Clamp_NormalPosition_IsRightBelowCursor()
    {
        (double x, double y) = Clamp(anchorX: 500, anchorY: 300, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);

        Assert.Equal(512, x);
        Assert.Equal(312, y);
    }

    [Fact]
    public void Clamp_RespectsCustomOffset()
    {
        (double x, double y) = MonitorBoundsHelper.ClampPopupPosition(
            500, 300, PopupW, PopupH, 0, 0, 1920, 1040, offsetDip: 30, marginDip: 8);

        Assert.Equal(530, x);
        Assert.Equal(330, y);
    }

    [Fact]
    public void Clamp_NoRoomOnRight_FlipsToLeftOfCursor()
    {
        // 右下角：右下方放不下，翻到光标左上方。
        (double x, double y) = Clamp(anchorX: 1900, anchorY: 1020, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);

        Assert.Equal(1900 - PopupW - 12, x);
        Assert.Equal(1020 - PopupH - 12, y);
        AssertInsideWorkArea(x, y, 0, 0, 1920, 1040);
    }

    [Fact]
    public void Clamp_NoRoomOnRightAndNoRoomOnLeft_ClampsToRightEdge()
    {
        // 浮窗很宽、光标离左缘不够远：右侧放不下，翻到左侧也放不下 → 钳制到右边界。
        (double x, _) = MonitorBoundsHelper.ClampPopupPosition(
            anchorX: 400, anchorY: 400, 800, 200, workLeft: 0, workTop: 0, workWidth: 1000, workHeight: 1000);

        Assert.Equal(1000 - 800 - 8, x);
    }

    [Fact]
    public void Clamp_NoRoomBelow_FlipsAboveCursor()
    {
        (double _, double y) = Clamp(anchorX: 500, anchorY: 900, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);

        Assert.Equal(900 - PopupH - 12, y);
    }

    [Fact]
    public void Clamp_NoRoomBelowAndNoRoomAbove_ClampsToBottomEdge()
    {
        (double _, double y) = MonitorBoundsHelper.ClampPopupPosition(
            500, 100, 444, 900, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1000);
        Assert.Equal(1000 - 900 - 8, y);
    }

    [Fact]
    public void Clamp_XAndY_AreIndependent()
    {
        // 靠右但不靠下：X 翻转，Y 保持右下方。
        (double x, double y) = Clamp(anchorX: 1900, anchorY: 300, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);
        Assert.Equal(1900 - PopupW - 12, x);
        Assert.Equal(312, y);

        // 靠下但不靠右：Y 翻转，X 保持右下方。
        (x, y) = Clamp(anchorX: 500, anchorY: 1020, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);
        Assert.Equal(512, x);
        Assert.Equal(1020 - PopupH - 12, y);
    }

    [Fact]
    public void Clamp_CursorOutsideWorkArea_StillLandsInside()
    {
        // 光标落在工作区外（任务栏 / 另一块屏幕）：结果仍钳制在本工作区内。
        (double x, double y) = Clamp(anchorX: 5000, anchorY: 5000, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);

        AssertInsideWorkArea(x, y, 0, 0, 1920, 1040);
        Assert.Equal(1920 - PopupW - 8, x);
        Assert.Equal(1040 - PopupH - 8, y);
    }

    [Fact]
    public void Clamp_SecondaryMonitorWithNegativeCoordinates_StaysOnThatMonitor()
    {
        // 副屏在主屏左上方：工作区完全为负坐标。
        const double left = -1920, top = -1080, width = 1920, height = 1040;

        (double x, double y) = Clamp(anchorX: -1500, anchorY: -800, workLeft: left, workTop: top, workWidth: width, workHeight: height);
        Assert.Equal(-1500 + 12, x);
        Assert.Equal(-800 + 12, y);

        (x, y) = Clamp(anchorX: -20, anchorY: -60, workLeft: left, workTop: top, workWidth: width, workHeight: height);
        Assert.Equal(-20 - PopupW - 12, x);
        Assert.Equal(-60 - PopupH - 12, y);
        AssertInsideWorkArea(x, y, left, top, width, height);

        // 负坐标下的翻转：光标离左 / 上边缘足够远，翻过去仍在副屏内。
        (x, y) = MonitorBoundsHelper.ClampPopupPosition(-100, -100, 800, 900, left, top, width, height);
        Assert.Equal(-100 - 800 - 12, x);
        Assert.Equal(-100 - 900 - 12, y);
        AssertInsideWorkArea(x, y, left, top, width, height);

        // 负坐标、光标落在副屏左上角之外且浮窗很大：右下方和翻转位置都放不下 → 钳制到离光标最近的左 / 上边界。
        (x, y) = MonitorBoundsHelper.ClampPopupPosition(-1930, -1090, 1500, 950, left, top, width, height);
        Assert.Equal(left + 8, x);
        Assert.Equal(top + 8, y);
        AssertInsideWorkArea(x, y, left, top, width, height);

        // 光标在副屏右下角之外：两者都放不下 → 钳制到右 / 下边界。
        (x, y) = MonitorBoundsHelper.ClampPopupPosition(-440, -60, 1500, 1010, left, top, width, height);
        Assert.Equal(left + width - 1500 - 8, x);
        Assert.Equal(top + height - 1010 - 8, y);
        AssertInsideWorkArea(x, y, left, top, width, height);
    }

    [Fact]
    public void Clamp_SecondaryMonitorToTheRight_UsesItsOwnBounds()
    {
        (double x, double y) = Clamp(anchorX: 3800, anchorY: 1000, workLeft: 1920, workTop: 0, workWidth: 1920, workHeight: 1040);

        AssertInsideWorkArea(x, y, 1920, 0, 1920, 1040);
        Assert.True(x >= 1920);
    }

    [Fact]
    public void Clamp_PopupWiderThanWorkArea_CentersInsteadOfInverting()
    {
        // 工作区（减去边距后）比浮窗还窄：不能返回反向区间或 NaN，应居中、两侧对称溢出。
        (double x, double y) = MonitorBoundsHelper.ClampPopupPosition(
            200, 200, 800, 900,
            workLeft: -1000, workTop: -600, workWidth: 500, workHeight: 400);

        Assert.Equal(-1000 + (500 - 800) / 2.0, x);
        Assert.Equal(-600 + (400 - 900) / 2.0, y);

        // 仅一个维度放不下：另一个维度仍按常规规则处理。
        (x, y) = MonitorBoundsHelper.ClampPopupPosition(
            200, 200, 800, 100,
            workLeft: 0, workTop: 0, workWidth: 500, workHeight: 1040);
        Assert.Equal((500 - 800) / 2.0, x);
        Assert.Equal(212, y);
    }

    [Fact]
    public void ClampPhysical_PortraitLeftSecondaryMonitorAt150Percent_StaysInsideBounds()
    {
        // 竖屏左副屏：(-1600, 0, 1600x2560)，缩放 1.5x
        var work = new PixelRect(-1600, 0, 1600, 2560);
        (int leftPx, int topPx) = MonitorBoundsHelper.ClampPopupPositionPhysical(
            anchorX: -1200,
            anchorY: 400,
            popupWidthDip: PopupW,
            popupHeightDip: PopupH,
            workAreaPx: work,
            dpiScale: 1.5);

        Assert.Equal(-1200 + 18, leftPx);
        Assert.Equal(400 + 18, topPx);
        Assert.True(leftPx >= work.X + 12);
        Assert.True(leftPx + (int)Math.Round(PopupW * 1.5) <= work.X + work.Width - 12);

        // 右下角越界：翻转到左上方，仍完全落在负坐标副屏内。
        (leftPx, topPx) = MonitorBoundsHelper.ClampPopupPositionPhysical(
            anchorX: -40,
            anchorY: 2520,
            popupWidthDip: PopupW,
            popupHeightDip: PopupH,
            workAreaPx: work,
            dpiScale: 1.5);

        Assert.True(leftPx >= work.X + 12);
        Assert.True(topPx >= work.Y + 12);
        Assert.True(leftPx + (int)Math.Round(PopupW * 1.5) <= work.X + work.Width - 12);
        Assert.True(topPx + (int)Math.Round(PopupH * 1.5) <= work.Y + work.Height - 12);
    }

    [Fact]
    public void Clamp_ExactFit_IsNotFlipped()
    {
        // 恰好贴着右 / 下边界（含边距）：不必翻转。
        double anchorX = 1920 - 8 - PopupW - 12;
        double anchorY = 1040 - 8 - PopupH - 12;
        (double x, double y) = Clamp(anchorX, anchorY, workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040);

        Assert.Equal(anchorX + 12, x);
        Assert.Equal(anchorY + 12, y);
    }

    [Theory]
    [InlineData(-5000, -3000, -1920, -1080, 1920, 1040)]
    [InlineData(-1, -1, -1920, -1080, 1920, 1040)]
    [InlineData(-1919, -1079, -1920, -1080, 1920, 1040)]
    [InlineData(0, 0, 0, 0, 1920, 1040)]
    [InlineData(1919, 1039, 0, 0, 1920, 1040)]
    [InlineData(959, 519, 0, 0, 1920, 1040)]
    [InlineData(-300.5, -200.25, -1280, -1024, 1280, 984)]
    public void Clamp_AnywhereInWorkArea_NeverOverflows(
        double anchorX, double anchorY, double left, double top, double width, double height)
    {
        (double x, double y) = Clamp(anchorX, anchorY, left, top, width, height);

        AssertInsideWorkArea(x, y, left, top, width, height);
    }

    private static (double X, double Y) Clamp(
        double anchorX, double anchorY, double workLeft, double workTop, double workWidth, double workHeight)
        => MonitorBoundsHelper.ClampPopupPosition(
            anchorX, anchorY, PopupW, PopupH, workLeft, workTop, workWidth, workHeight);

    private static void AssertInsideWorkArea(
        double x, double y, double left, double top, double width, double height)
    {
        Assert.False(double.IsNaN(x) || double.IsNaN(y));
        Assert.True(x >= left + 8 - 1e-9, $"X={x} 越过左边界 {left + 8}");
        Assert.True(y >= top + 8 - 1e-9, $"Y={y} 越过上边界 {top + 8}");
        Assert.True(x + PopupW <= left + width - 8 + 1e-9, $"X={x} 越过右边界");
        Assert.True(y + PopupH <= top + height - 8 + 1e-9, $"Y={y} 越过下边界");
    }

    // ------------------------------------------------------------------ 主题

    [Theory]
    [InlineData("System", true, AppTheme.Light)]
    [InlineData("System", false, AppTheme.Dark)]
    [InlineData("Light", true, AppTheme.Light)]
    [InlineData("Light", false, AppTheme.Light)]
    [InlineData("Dark", true, AppTheme.Dark)]
    [InlineData("Dark", false, AppTheme.Dark)]
    [InlineData(" light ", false, AppTheme.Light)] // 大小写与空白不敏感
    [InlineData("DARK", true, AppTheme.Dark)]
    [InlineData("", false, AppTheme.Dark)] // 空值按 System 处理
    [InlineData(null, true, AppTheme.Light)]
    [InlineData("Nonsense", true, AppTheme.Light)]
    public void ResolveEffectiveTheme_FollowsConfigOrSystem(string? configured, bool systemLight, AppTheme expected)
    {
        Assert.Equal(expected, ThemeManager.ResolveEffectiveTheme(configured, systemLight));
    }
}
