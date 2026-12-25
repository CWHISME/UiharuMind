/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using Avalonia.Controls;

namespace UiharuMind.Features.Conversation.SidePanels;

/// <summary>右栏 worktree 切换块：展开时现扫一次候选</summary>
public partial class WorktreePickerView : UserControl
{
    public WorktreePickerView()
    {
        InitializeComponent();
    }

    private void OnWorktreeFlyoutOpening(object? sender, EventArgs e)
    {
        if (DataContext is WorktreePickerViewData data) _ = data.RefreshAsync();
    }
}
