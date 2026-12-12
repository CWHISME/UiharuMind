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
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Avalonia.Interactivity;
using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind;
using UiharuMind.Core.Core;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation;
using UiharuMind.Shared.Controls;
using UiharuMind.Shared.Shell;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Conversation.View;

/// <summary>
/// 输入区：附件 chips、状态行、各处待发提示、补全候选、输入框与工具行。
///
/// 它只做界面这一层——值都挂在会话视图模型上，这里负责键盘与粘贴这些需要控件才知道的事：
/// 补全的键位为什么不能在 KeyBindings 里改道、听写按钮为什么要等挂上视觉树才建，都记在方法上。
///
/// <para>
/// <b>入口</b>：<see cref="OnComposerKeyDown"/> 补全键位
///   · <see cref="AttachDictation"/> 听写挂接
///   · <see cref="OnPastingFromClipboard"/> 粘贴图
///   · <see cref="OnUsageFlyoutOpened"/> 上下文面板现算
/// </para>
/// </summary>
public partial class ConversationComposerView : UserControl
{
    private TextBoxDictationTarget? _dictationTarget;
    private ComposerDictationViewData? _dictation;
    private ConversationViewModel? _viewModel;

    public ConversationComposerView()
    {
        InitializeComponent();
        // 点名补全:↑↓ 与 Esc 没有对应的 KeyBinding,走路由事件即可。
        // 回车与 Tab 则相反——它们绑在输入框的 KeyBindings 上,而 Avalonia 由
        // KeyboardDevice.ProcessRawEvent 沿视觉父链在 raise 路由事件之前就处理掉 KeyBindings,
        // 因此那两个键是在 SendMessage/InputExtra 命令入口改道的,不在本控件。
        ComposerBorder.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        SkillPicker.PointerReleased += OnSkillPickerPointerReleased;
        InputBox.PropertyChanged += OnInputBoxPropertyChanged; //@ 补全要知道光标在哪
        InputBox.PastingFromClipboard += OnPastingFromClipboard;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null) _viewModel.Palette.CandidateAccepted -= OnCandidateAccepted;
        _viewModel = DataContext as ConversationViewModel;
        if (_viewModel != null) _viewModel.Palette.CandidateAccepted += OnCandidateAccepted;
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
        if (_dictation != null || App.Services?.GetService<IDictationService>() is not { } service) return;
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

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ConversationViewModel vm || !vm.Palette.IsPickerOpen) return;

        switch (e.Key)
        {
            case Key.Down:
                vm.Palette.MoveSelection(1);
                break;
            case Key.Up:
                vm.Palette.MoveSelection(-1);
                break;
            case Key.Escape:
                vm.Palette.Dismiss();
                break;
            case Key.Enter:
                if (!vm.AcceptCandidate()) return;
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSkillPickerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 选中在 PointerPressed 阶段已经落到 SelectedIndex,这里直接采纳
        if (DataContext is ConversationViewModel vm) vm.AcceptCandidate();
    }

    /// <summary>采纳补全后把焦点与光标交还输入框（落在补进去的那段之后），否则用户得自己点一下才能接着写</summary>
    private void OnCandidateAccepted(int caret)
    {
        InputBox.Focus();
        InputBox.CaretIndex = Math.Clamp(caret, 0, InputBox.Text?.Length ?? 0);
    }

    private void OnInputBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.CaretIndexProperty && DataContext is ConversationViewModel vm)
        {
            vm.OnComposerCaretChanged(InputBox.CaretIndex);
        }
    }

    private async void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConversationViewModel vm) return;

        // 剪贴板含图片:以内存字节加入附件,并拦截默认文本粘贴。
        // 取剪贴板图是"产出"语义,这张整屏级的位图归本方法所有,转成字节后当场释放——
        // 附件盘只吃字节,不留位图,所以没人会再用它
        using Bitmap? bitmap = await App.Clipboard.GetImageFromClipboard();
        if (bitmap == null) return;

        vm.Tray.AddAttachmentBytes(bitmap.BitmapToBytes());
        e.Handled = true;
    }

}
