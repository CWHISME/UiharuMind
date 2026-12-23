using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;
using UiharuMind.Shared.WindowManagement;
using UiharuMind.Shared.Windows;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 全局实时语音面板：跟随实时语音服务显隐，屏幕底部居中，与会话窗口无关。
///
/// 会话输入框原先内嵌一条状态条，但那是每个会话 VM 各挂一份 <c>Realtime</c>：
/// 浮窗 VM 没挂服务，绑定求不出值就常驻显示、按钮还错乱；关掉会话窗口面板也跟着没了。
/// 这里改成全局单例一份、只显隐不关（同 <see cref="DictationIndicatorWindow"/> 的存活口径），
/// 因此会话（含浮窗）关闭后仍能看见状态、打断/提交/结束后台那一路语音。
/// </summary>
public partial class RealtimeVoiceIndicatorWindow : UiharuWindowBase
{
    private const int BottomMargin = 96;
    private bool _userMoved; // 用户拖过之后就尊重其位置，不再每次显示都拉回底部

    /// <summary>辅助浮窗：不占 Dock 图标，且置顶档位为常驻窗口最高</summary>
    public override bool ContributesToMacRegularMode => false;

    public override EOverlayWindowLevel OverlayWindowLevel => EOverlayWindowLevel.AudioIndicator;

    /// <summary>构造窗口（经 <see cref="Attach"/> 按实时语音状态显隐）</summary>
    public RealtimeVoiceIndicatorWindow()
    {
        InitializeComponent();
        this.SetSimpledecorationPureWindow(isTopmost: true);
        // 面板要能点按钮（打断/结束），所以不设点击穿透；但别抢焦点，语音中用户可能在别处干活
        ShowActivated = false;
        CanResize = false;
    }

    /// <summary>
    /// 把全局面板挂到实时语音服务：进行时显示、结束隐藏。
    /// </summary>
    /// <param name="service">全局实时语音服务（单例）</param>
    /// <returns>面板数据（随应用存活，供启动处持有）</returns>
    public static RealtimeVoiceViewData Attach(IRealtimeVoiceService service)
    {
        RealtimeVoiceViewData data = new(service);
        RealtimeVoiceIndicatorWindow? window = null;
        data.ActiveChanged += () =>
        {
            if (!data.IsActive)
            {
                window?.Hide();
                return;
            }
            if (window == null)
            {
                window = new RealtimeVoiceIndicatorWindow { DataContext = data };
                // 纳入窗口注册表，让 Windows 的置顶重排也把本面板按档位抬到最上
                WindowRegistry.GetOrCreateList(typeof(RealtimeVoiceIndicatorWindow)).Add(window);
            }
            if (!window.IsVisible) window.Show();
            // 只显隐不关，OnOpened 只有首次触发；每次复显都要重新抬到最高档
            OverlayWindowService.ApplyNativeWindowLevel(window, EOverlayWindowLevel.AudioIndicator);
            if (!window._userMoved)
            {
                window.PlaceAtBottom();
                // 按内容定宽，量好之后再摆一次
                Dispatcher.UIThread.Post(window.PlaceAtBottom, DispatcherPriority.Loaded);
            }
        };
        return data;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // 原生层级要等有了句柄才设得上：面板始终压在其它窗口之上（仅低于全屏截图遮罩）
        this.SetSimpledecorationPureWindow(isTopmost: true);
        OverlayWindowService.ApplyNativeWindowLevel(this, EOverlayWindowLevel.AudioIndicator);
    }

    /// <summary>空白处按下可拖动面板；按钮上按下留给按钮自己处理，不当成拖动</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Button) return;
        _userMoved = true;
        BeginMoveDrag(e);
    }

    // 当前屏幕工作区的底部居中
    private void PlaceAtBottom()
    {
        Screen screen = App.ScreensService.GetSafeActivationScreen();
        double scaling = screen.Scaling;
        int width = (int)Math.Ceiling(Bounds.Width * scaling);
        int height = (int)Math.Ceiling(Bounds.Height * scaling);
        PixelRect area = screen.WorkingArea;
        Position = new PixelPoint(area.X + (area.Width - width) / 2,
            area.Bottom - height - (int)(BottomMargin * scaling));
    }
}
