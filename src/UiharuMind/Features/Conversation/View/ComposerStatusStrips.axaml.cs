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
/// 输入框上方那几摞状态条：子代理处境、后台任务、群审批、群待接收、待发插话。
/// DataContext 是会话视图模型（从输入区继承）
/// </summary>
public partial class ComposerStatusStrips : UserControl
{
    public ComposerStatusStrips()
    {
        InitializeComponent();
    }
}
