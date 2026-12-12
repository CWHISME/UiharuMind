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
/// 输入区上方的待发附件 chips 与「图白发」警示。DataContext 是附件盘（<c>Tray</c>），
/// 由 <see cref="ConversationComposerView"/> 显式赋过去
/// </summary>
public partial class ComposerAttachmentChips : UserControl
{
    public ComposerAttachmentChips()
    {
        InitializeComponent();
    }
}
