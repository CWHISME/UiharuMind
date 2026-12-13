using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Svg.Skia;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Shared.Services;

namespace UiharuMind.Desktop;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (TryRelaunchAsAdministrator(args)) return;
#if WINDOWS
        UiharuMind.Platform.Windows.WindowsPlatform.Install();
#endif

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
        GC.KeepAlive(typeof(SvgImageExtension).Assembly);
        GC.KeepAlive(typeof(Avalonia.Svg.Skia.Svg).Assembly);
    }

    private static bool TryRelaunchAsAdministrator(string[] args)
    {
        if (!OperatingSystem.IsWindows() ||
            Debugger.IsAttached ||
            !ConfigManager.Instance.Setting.EnableFullscreenGameInputSupport)
        {
            return false;
        }

        return ApplicationRestartService.TryRestartAsAdministrator(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => ConfigureComposition(ConfigureWindowingBackend(AppBuilder.Configure<App>()))
            .LogToTrace()
            .With(new MacOSPlatformOptions() { ShowInDock = false });
    
    /// <summary>
    /// Windows：合成模式绕开 WinUIComposition。
    /// <para>
    /// WinUI 合成走 <c>ICompositor5.RequestCommitAsync</c> 提交帧，它在 D3D 设备丢失
    /// （驱动重置、电源状态切换、虚拟机暂停恢复）后完成回调可能永远不来（Avalonia #21142 / #20583）：
    /// 界面冻在最后一帧、窗口照常能拖、点击有响应但画面不动，而看门狗只会强推下一 tick 救不回上屏。
    /// 改走 DirectComposition 后没有这条提交链路，从根上绕开；它起不来再退回 RedirectionSurface 兜底。
    /// </para>
    /// </summary>
    /// <param name="builder">应用构建器</param>
    /// <returns>配置好的构建器</returns>
    private static AppBuilder ConfigureComposition(AppBuilder builder)
    {
        if (!OperatingSystem.IsWindows()) return builder;
        return builder.With(new Win32PlatformOptions
        {
            CompositionMode =
            [
                Win32CompositionMode.DirectComposition,
                Win32CompositionMode.RedirectionSurface
            ]
        });
    }

    /// <summary>
    /// 选择窗口后端。当前全平台统一走系统默认检测。
    /// </summary>
    /// <param name="builder">应用构建器</param>
    /// <returns>已选定后端的构建器</returns>
    private static AppBuilder ConfigureWindowingBackend(AppBuilder builder) => builder.UsePlatformDetect();
}
