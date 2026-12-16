using System.Windows;

namespace VeloTrans.App;

/// <summary>
/// M1-1 空壳入口：仅保证项目可编译。托盘、浮窗、截图选区与设置窗在后续批次实现。
/// </summary>
public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        // 尚无任何窗口与托盘逻辑：直接退出，避免留下无界面的残留进程。
        Shutdown();
    }
}
