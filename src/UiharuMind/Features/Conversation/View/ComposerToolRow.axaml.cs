/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.Core.Core;
using UiharuMind.Features.Audio;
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
        DictationButton.Content = _dictation;
        DictationButton.IsVisible = true;
    }

    private void DetachDictation()
    {
        _dictation?.Dispose();
        _dictationTarget?.Dispose();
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
