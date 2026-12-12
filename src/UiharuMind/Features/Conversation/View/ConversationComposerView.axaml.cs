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
using Avalonia.Media.Imaging;
using System;
using System.Threading.Tasks;
using UiharuMind.Features.Conversation;
using UiharuMind.Shared.Shell;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Conversation.View;

/// <summary>
/// 输入区的骨架：状态条（<see cref="ComposerStatusStrips"/>）、附件 chips、两处宿主注入槽、
/// 补全候选列表、输入框、工具行（<see cref="ComposerToolRow"/>）。
///
/// 这里只留「输入框与它的邻居」这件事——值都挂在会话视图模型上，本文件负责键盘与粘贴这些
/// 需要控件才知道的事：补全的键位为什么不能在 KeyBindings 里改道、粘贴图为什么当场转字节，
/// 都记在方法上。听写与上下文面板的现算随工具行走（见 <see cref="ComposerToolRow"/>）。
///
/// <para>
/// <b>入口</b>：<see cref="OnComposerKeyDown"/> 补全键位
///   · <see cref="OnPastingFromClipboard"/> 粘贴图
///   · <see cref="OnCandidateAccepted"/> 采纳候选后交还焦点
/// </para>
/// </summary>
public partial class ConversationComposerView : UserControl
{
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
        // 听写往这个输入框里填字,而它住在工具行里:构造期接上,那边挂上视觉树时才建得出按钮
        ToolRow.InputBox = InputBox;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null) _viewModel.Palette.CandidateAccepted -= OnCandidateAccepted;
        _viewModel = DataContext as ConversationViewModel;
        if (_viewModel != null) _viewModel.Palette.CandidateAccepted += OnCandidateAccepted;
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
