/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.Features.Audio;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 会话区外壳：三行（头部 / 消息流 / composer）+ 整块的拖放蒙版。
///
/// 这里只留三件必须跨三段的事：按行摆好三个子控件、把拖进来的文件交给附件盘、Ctrl/⌘+F 打开搜索。
/// 滚动在 <see cref="View.ConversationStreamView"/>，输入在 <see cref="View.ConversationComposerView"/>；
/// 四处内容槽由宿主页给，子控件用 <c>RelativeSource AncestorType=ConversationView</c> 回到这里取。
/// </summary>
public partial class ConversationView : UserControl
{
    public static readonly StyledProperty<object?> HeaderExtraProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(HeaderExtra));

    public static readonly StyledProperty<object?> ComposerTopProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(ComposerTop));

    public static readonly StyledProperty<object?> ComposerToolsProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(ComposerTools));

    public static readonly StyledProperty<object?> EmptyContentProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(EmptyContent));

    /// <summary>头部右侧动作区内容</summary>
    public object? HeaderExtra
    {
        get => GetValue(HeaderExtraProperty);
        set => SetValue(HeaderExtraProperty, value);
    }

    /// <summary>输入框上方内容(如附件 chips)</summary>
    public object? ComposerTop
    {
        get => GetValue(ComposerTopProperty);
        set => SetValue(ComposerTopProperty, value);
    }

    /// <summary>composer 工具行内容(模式/权限/附件按钮等)</summary>
    public object? ComposerTools
    {
        get => GetValue(ComposerToolsProperty);
        set => SetValue(ComposerToolsProperty, value);
    }

    /// <summary>消息为空时的引导内容</summary>
    public object? EmptyContent
    {
        get => GetValue(EmptyContentProperty);
        set => SetValue(EmptyContentProperty, value);
    }

    public ConversationView()
    {
        long ctorBegin = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        InitializeComponent();
        // 整块会话区域都接受文件拖放(不只是输入区):消息流、空白、头部都能放手,
        // 统一进附件盘/输入框。非文件拖放(文本等)仍交给子控件自己处理,见 OnDragOver
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Ctrl/⌘+F 打开会话内搜索。隧道阶段拦:焦点在输入框里时也得认
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
        global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End("page/conversationview-ctor", ctorBegin);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        // 实时语音进行中按 Esc 退出（只停听与念，不取消仍在跑的 Agent 轮）
        if (e.Key == Key.Escape)
        {
            IRealtimeVoiceService? realtime = App.Services?.GetService<IRealtimeVoiceService>();
            if (realtime?.IsActive == true)
            {
                _ = realtime.StopAsync();
                e.Handled = true;
                return;
            }
        }
        // 实时期间输入框是禁用的：Enter 接手为「立刻发送」的兜底（方案 7.4）。
        // 在隧道阶段拦下，别让焦点上按钮（麦克风按钮）的 Enter 激活先把实时停了；
        // 不在 Listening 时 RequestCommit 自己是空操作。
        if (e.Key == Key.Enter && e.Source is not TextBox &&
            App.Services?.GetService<IRealtimeVoiceService>() is { IsActive: true } realtimeVoice)
        {
            _ = realtimeVoice.RequestCommit();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.F || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
        if (DataContext is not ConversationViewModel vm) return;

        vm.Search.Open();
        e.Handled = true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        // 只在文件拖放时介入:文本/URI 等拖放交由子控件(如输入框)自己决定,
        // 根控件把 effects 统一设成 None 会覆盖掉它们的处理。非文件拖放顺带收起残留在高亮
        bool isFile = e.DataTransfer.Formats.Any(f => f == DataFormat.File);
        DropOverlay.IsVisible = isFile;
        if (!isFile) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        // DragLeave 是冒泡路由事件:指针在根内部跨过子控件边界也会冒泡上来,不能见着就收。
        // 只有指针真的离开整个会话区(位置超出本控件 bounds)才收起蒙版,否则内部移动会反复闪烁
        Point p = e.GetPosition(this);
        if (p.X < 0 || p.Y < 0 || p.X > Bounds.Width || p.Y > Bounds.Height)
            DropOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        if (!e.DataTransfer.Formats.Any(f => f == DataFormat.File)) return;
        if (DataContext is not ConversationViewModel vm) return;

        foreach (var item in e.DataTransfer.Items)
        {
            if (item.TryGetRaw(DataFormat.File) is IStorageItem storageItem)
            {
                string? path = storageItem.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;

                // 目录:不进附件盘(附件盘只收文件,目录没有可预览/可读取的内容),
                // 直接把路径文本附加到输入框,由用户自己决定何时发给谁
                if (Directory.Exists(path))
                {
                    vm.InputText = string.IsNullOrWhiteSpace(vm.InputText)
                        ? path
                        : $"{vm.InputText}\n{path}";
                    continue;
                }

                vm.Tray.AddAttachmentPath(path);
            }
        }

        e.Handled = true;
    }
}
