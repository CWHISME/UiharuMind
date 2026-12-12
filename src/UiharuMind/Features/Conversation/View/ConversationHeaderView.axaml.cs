/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Avalonia.Controls;

namespace UiharuMind.Features.Conversation.View;

/// <summary>
/// 会话头：标题、模型名与供应商读数、会话编号、子会话动作。
///
/// 纯绑定，没有一行逻辑——之所以还是个控件，是为了让「头部」在这一层有个名字：
/// 它原先和消息流、输入区挤在同一个 885 行的 XAML 里，改一处得先在文件里找半天。
/// </summary>
public partial class ConversationHeaderView : UserControl
{
    public ConversationHeaderView()
    {
        InitializeComponent();
    }
}
