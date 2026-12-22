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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // 会话页先建控件树、后设 DataContext：挂载时 vm 还是 null，那时构建的
        // 是纯听写数据（与麦克风模板类型不符）。vm 到位后升级成组合入口。
        if (VisualRoot != null) AttachDictation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachDictation();
        base.OnDetachedFromVisualTree(e);
    }

    // 输入框就是听写的去向：按钮与按住说话都往这里填。无头测试没有服务容器，按钮就不出现
    private void AttachDictation()
    {
        if (InputBox == null) return;
        if (App.Services?.GetService<IDictationService>() is not { } service) return;

        // 尚未建听写数据时补建（换会话不会重建，只升级入口）
        if (_dictation == null)
        {
            _dictationTarget = new TextBoxDictationTarget(InputBox, service);
            _dictation = new ComposerDictationViewData(service, _dictationTarget, () => SettingConfig.Current);
        }

        // 实时与消息服务都在容器里时一律用组合入口：麦克风模板的 DataType 是 ComposerMicViewData，
        // 退回纯听写数据会导致类型不匹配、按钮占位但图标空白。绑定工厂延迟到长按那一刻再从
        // DataContext 取 vm——挂载/DataContext 变更的时序不再影响能否构建。
        IRealtimeVoiceService? realtime = App.Services?.GetService<IRealtimeVoiceService>();
        IMessageService? messages = App.Services?.GetService<IMessageService>();
        if (realtime != null && messages != null && _mic is not ComposerMicViewData)
        {
            // _mic 此刻只可能是 _dictation 本身（纯听写），它会被新组合对象接管，不能 dispose
            _mic = new ComposerMicViewData(_dictation, realtime, messages,
                () => (DataContext as ConversationViewModel)?.CreateRealtimeBinding(),
                result =>
                {
                    messages.ShowNotification(result.Reason ?? UiharuMind.Shared.Services.Loc.Text(
                        UiharuMind.Generated.LangKey.RealtimeStartFailed, ""), severity: MessageSeverity.Warning);
                    return Task.CompletedTask;
                }, UiharuMind.Core.AI.Audio.RealtimeVoiceSettingConfig.Current);
        }
        else if (_mic == null)
        {
            _mic = _dictation;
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
