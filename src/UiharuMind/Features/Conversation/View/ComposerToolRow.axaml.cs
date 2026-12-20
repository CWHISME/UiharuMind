/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.Core.Core;
using UiharuMind.Features.Audio;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation;

namespace UiharuMind.Features.Conversation.View;

/// <summary>
/// 输入区工具行：左边那排开关（模式 / 发送身份 / 权限 / 记忆 / 附件 / 朗读 / 听写 / 设置），
/// 右边上下文环与停止、发送。DataContext 是会话视图模型。
///
/// 听写要往输入框里填字，所以它得知道那个 <see cref="TextBox"/>——由
/// <see cref="ConversationComposerView"/> 在构造时接上，本控件不自己去树上找。
/// </summary>
public partial class ComposerToolRow : UserControl
{
    private TextBoxDictationTarget? _dictationTarget;
    private ComposerDictationViewData? _dictation;
    private IDisposable? _mic; //绑定内容：听写视图数据，或组合后的麦克风视图数据
    private TextBox? _inputBox;

    /// <summary>
    /// 听写的去向（输入区那个输入框）。由输入区在构造时赋；挂上视觉树之后才接上来的话，
    /// 这里补建一次——<see cref="OnAttachedToVisualTree"/> 那一次已经错过了
    /// </summary>
    public TextBox? InputBox
    {
        get => _inputBox;
        set
        {
            _inputBox = value;
            if (VisualRoot != null) AttachDictation();
        }
    }

    public ComposerToolRow()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachDictation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachDictation();
        base.OnDetachedFromVisualTree(e);
    }

    // 输入框就是听写的去向：按钮与按住说话都往这里填。无头测试没有服务容器，按钮就不出现
    private void AttachDictation()
    {
        if (_dictation != null || InputBox == null) return;
        if (App.Services?.GetService<IDictationService>() is not { } service) return;
        _dictationTarget = new TextBoxDictationTarget(InputBox, service);
        _dictation = new ComposerDictationViewData(service, _dictationTarget, () => SettingConfig.Current);
        _mic = _dictation;

        // 实时语音服务与消息服务都在容器里、VM 提供绑定工厂时，换成组合后的麦克风入口
        IRealtimeVoiceService? realtime = App.Services?.GetService<IRealtimeVoiceService>();
        IMessageService? messages = App.Services?.GetService<IMessageService>();
        ConversationViewModel? vm = DataContext as ConversationViewModel;
        if (realtime != null && messages != null && vm != null)
        {
            _mic = new ComposerMicViewData(_dictation, realtime, messages,
                () => vm.CreateRealtimeBinding(),
                result =>
                {
                    messages.ShowNotification(result.Reason ?? UiharuMind.Shared.Services.Loc.Text(
                        UiharuMind.Generated.LangKey.RealtimeStartFailed, ""), severity: MessageSeverity.Warning);
                    return Task.CompletedTask;
                });
        }

        DictationButton.Content = _mic;
        DictationButton.IsVisible = true;
    }

    private void DetachDictation()
    {
        _mic?.Dispose();
        if (!ReferenceEquals(_mic, _dictation)) _dictation?.Dispose();
        _dictationTarget?.Dispose();
        _mic = null;
        _dictation = null;
        _dictationTarget = null;
        DictationButton.Content = null;
        DictationButton.IsVisible = false;
    }

    /// <summary>
    /// 上下文面板打开：草稿估算与上限区间都在这一刻现算。
    ///
    /// 草稿只在打开时数一次（跟着打字实时数就是整段全文重算）；下限则要按此刻的占用算——
    /// 面板可能开了很久，占用早不是打开那一刻的数了
    /// </summary>
    private void OnUsageFlyoutOpened(object? sender, EventArgs e)
    {
        if (DataContext is not ConversationViewModel vm) return;
        vm.Usage.CountDraft(vm.InputText);
        vm.Budget.Refresh();
    }
}
