using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Controls;
using Semi.Avalonia;
using UiharuMind.Shared.Controls;
[assembly: AvaloniaTestApplication(typeof(UiharuMind.App.Tests.Headless.HeadlessTestApp))]

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 无头测试用的应用实例。
///
/// <b>刻意不复用 <c>UiharuMind.App</c></b>：那一个的
/// <c>OnFrameworkInitializationCompleted</c> 会建托盘、建常驻窗口、挂全局键盘钩子、
/// 拉起整套 Core 管理器——测一个气泡的排版不该把半个应用叫醒，而且那些东西在 CI 上根本起不来。
///
/// 这里只搬<b>控件模板与资源</b>那一层，也就是 <c>App.axaml</c> 里
/// <c>Application.Styles</c> / <c>Application.Resources</c> 的等价物。
/// 两边要同步：那边加一份主题，这边不加，症状是控件在测试里长得跟应用里不一样，
/// 或者干脆抛 <c>KeyNotFoundException</c>。
/// </summary>
public sealed class HeadlessTestApp : Application
{
    public override void Initialize()
    {
        Resources["ControlContentThemeFontSize"] = 13d;
        Resources["ToolTipBorderThemeThickness"] = new Thickness(1);
        FontFamily mainFont = new("avares://UiharuMind/Assets/Fonts#HarmonyOS Sans SC");
        Resources["MainFont"] = mainFont;
        Resources["ContentControlThemeFontFamily"] = mainFont;
        Resources.MergedDictionaries.Add(
            new ResourceInclude((Uri?)null) { Source = new Uri("avares://LiveMarkdown.Avalonia/Defaults.axaml") });

        Styles.Add(Include("avares://Semi.Avalonia.ColorPicker/Index.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomButtonStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomFontStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomInputStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomStatusStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomModelListStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomPopupStyle.axaml"));
        Styles.Add(Include("avares://UiharuMind/Assets/ThemeColors.axaml"));
        Styles.Add(new SemiTheme());
        Styles.Add(new Ursa.Themes.Semi.UrsaSemiTheme());
        Styles.Add(Include("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml"));
        Styles.Add(Include("avares://LiveMarkdown.Avalonia/Styles.axaml"));
        // 顺序与 App.axaml 一致:必须在 LiveMarkdown 之后才盖得住它硬写的字体
        Styles.Add(Include("avares://UiharuMind/Assets/Themes/CustomMarkdownStyle.axaml"));

        // App.axaml 里给两种图标按钮套 Ursa IconButton 的模板；不套的话它们在测试里没有模板、整个看不见
        if (this.TryFindResource(typeof(Ursa.Controls.IconButton), out object? iconButton) &&
            iconButton is ControlTheme iconButtonTheme)
        {
            Resources[typeof(ThemedIconButton)] = new ControlTheme(typeof(ThemedIconButton)) { BasedOn = iconButtonTheme };
            Resources[typeof(ThemedIconToggleButton)] =
                new ControlTheme(typeof(ThemedIconToggleButton)) { BasedOn = iconButtonTheme };
            // HoldButton 派生自 ThemedIconButton，但 ControlTheme 按精确类型匹配、不随继承走；
            // 与 App.axaml 同步注册，否则测试里它套不上图标模板（M1 换按钮的真实症状）
            Resources[typeof(HoldButton)] = new ControlTheme(typeof(HoldButton)) { BasedOn = iconButtonTheme };
        }
    }

    private static StyleInclude Include(string uri) =>
        new((Uri?)null) { Source = new Uri(uri) };

    /// <summary>
    /// 无头测试会话的入口（<c>[AvaloniaFact]</c> 按 <c>AvaloniaTestApplication</c> 找到它）。
    /// 渲染后端用 Avalonia 自带的无头实现，不碰 GPU 与窗口系统。
    ///
    /// <b>2026-09 起开真 Skia</b>（<c>UseHeadlessDrawing = false</c>）：默认的假绘制不产生像素，
    /// <c>CaptureRenderedFrame</c> 拿不到帧；换成 <c>UseSkia()</c> 后无头测试可以直接截图，
    /// 字体解析也是真实的。代价是布局/性能记账类测试的度量从「确定但假的 BareMinimum」
    /// 变成真实字体度量，全量跑过一轮适配过断言。
    /// </summary>
    /// <returns>应用构建器</returns>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessTestApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
