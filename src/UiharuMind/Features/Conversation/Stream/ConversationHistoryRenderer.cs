/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group.Away;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 把历史画进会话条目集合：回放一窗、往前续一窗、落盘后补渲染、原地替换一条。
/// 实时流由视图模型持有的那个转录器画，这里只管「从历史来」的那一半；两边对同一条消息的归属
/// 问的是同一份判据（<see cref="ConversationMessageOrigin"/>），用户气泡也共用 <see cref="CreateUserItems"/>
///
/// <para>
/// <b>入口</b>：<see cref="Append"/> / <see cref="Prepend"/> 把一段历史画进集合 ·
/// <see cref="AppendPersisted"/> 落盘那一段（三档派发在 .Persisted.cs）·
/// <see cref="Replace"/> 原地换一条 · <see cref="EnsureHandoffCard"/> 交接卡兜底 ·
/// <see cref="Build"/> / <see cref="CreateUserItems"/> 消息 → 条目（在 .Build.cs）
/// </para>
/// </summary>
public sealed partial class ConversationHistoryRenderer
{
    private readonly ConversationItemSink _sink;
    private readonly ConversationItemActions _itemActions; //给气泡接上来源（编辑/删除/分叉/重试）
    private readonly Func<CharacterData?> _characterSource; //会话角色：助手气泡的名字与头像
    private readonly Func<bool> _autoCollapseThinkingSource;
    private readonly Func<GroupDeliveryRenderer?> _deliverySource; //成员会话的群投递拆段；不是成员会话为 null
    private readonly Func<AgentPathResolver?> _pathsSource; //回放的生图、看图卡片按会话口径展开草稿目录简写

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="sink">条目集合的唯一写入口（判重按身份，不按引用或文本）</param>
    /// <param name="itemActions">气泡上的消息级操作</param>
    /// <param name="characterSource">当前会话的角色</param>
    /// <param name="autoCollapseThinkingSource">思考段收尾时是否自动折叠</param>
    /// <param name="deliverySource">群投递渲染器</param>
    public ConversationHistoryRenderer(ConversationItemSink sink,
        ConversationItemActions itemActions, Func<CharacterData?> characterSource,
        Func<bool> autoCollapseThinkingSource, Func<GroupDeliveryRenderer?> deliverySource,
        Func<AgentPathResolver?> pathsSource)
    {
        _sink = sink;
        _itemActions = itemActions;
        _characterSource = characterSource;
        _autoCollapseThinkingSource = autoCollapseThinkingSource;
        _deliverySource = deliverySource;
        _pathsSource = pathsSource;
    }

    /// <summary>
    /// 把一段历史追加到条目集合末尾（切会话时回放首屏）
    /// </summary>
    /// <param name="messages">历史</param>
    /// <param name="from">起始下标</param>
    /// <param name="to">结束下标（不含）</param>
    /// <param name="liveTail">这一段是不是还在长的尾巴，见 <see cref="Build"/></param>
    public void Append(IReadOnlyList<ChatMessage> messages, int from, int to, bool liveTail)
    {
        _sink.AddRange(Build(messages, from, to, liveTail));
    }

    /// <summary>
    /// 把一段历史前插到条目集合头部（往前续一窗）
    /// </summary>
    /// <param name="history">历史</param>
    /// <param name="range">要前插的区间</param>
    public void Prepend(IReadOnlyList<ChatMessage> history, (int From, int To) range)
    {
        List<ConversationItemBase> buffer = Build(history, range.From, range.To);
        for (int i = 0; i < buffer.Count; i++)
        {
            _sink.Insert(i, buffer[i]);
        }
    }

    /// <summary>
    /// 历史里的某一条被别处原地换掉了（后续报告替换了上一份）。
    ///
    /// <b>只重建那一条产出的条目</b>，不整份回放：markdown 是按条目、进视口才逐帧启用渲染器的
    /// （见 <c>SimpleMarkdownViewer</c>），清空重建等于让满屏气泡一起退回纯文本再一条条转回来
    /// ——用户看到的就是整个窗口闪一下。
    /// </summary>
    /// <param name="history">历史</param>
    /// <param name="index">被替换的下标</param>
    /// <param name="replaced">被换掉的那一条（靠它认回自己渲染出的条目）</param>
    public void Replace(IReadOnlyList<ChatMessage> history, int index, ChatMessage replaced)
    {
        // 旧那条产出的条目可能不止一个(工具卡、思考卡…),按来源整组认出来
        List<int> slots = new();
        for (int i = 0; i < _sink.Count; i++)
        {
            if (ReferenceEquals(_sink.Items[i].SourceMessage, replaced)) slots.Add(i);
        }

        // 那一条落在历史开窗之外(没渲染过),此刻也不该凭空补出来
        if (slots.Count == 0) return;

        List<ConversationItemBase> rebuilt = Build(history, index, index + 1);

        // 后续报告就是一条文本:能原地改就别动集合。摘掉再插回去会重建那一处的
        // markdown 渲染器(它按条目、进视口才启用),内容一字没变也要闪一下
        if (slots.Count == 1 && rebuilt is [TextConversationItem fresh] &&
            _sink.Items[slots[0]] is TextConversationItem existing)
        {
            fresh.Flush();
            existing.Message = fresh.Message;
            existing.Timestamp = fresh.Timestamp;
            _itemActions.Wire(existing, history[index]); //来源换人了,编辑/删除得指向新那条
            return;
        }

        for (int i = slots.Count - 1; i >= 0; i--)
        {
            _sink.RemoveAt(slots[i]);
        }

        for (int i = 0; i < rebuilt.Count; i++)
        {
            _sink.Insert(slots[0] + i, rebuilt[i]);
        }
    }

    /// <summary>
    /// 并发场景的交接卡兜底：压缩期间用户发了新消息，落盘路径不画交接文档，只有这里补画。
    /// 与 <see cref="Build"/> 的 HandoffNote 分支同源，不另写一份渲染逻辑
    /// </summary>
    /// <param name="history">历史</param>
    public void EnsureHandoffCard(IReadOnlyList<ChatMessage> history)
    {
        int index = HistoryHandoff.SupplyStartIndex(history);
        if (index < 0 || index >= history.Count) return;
        ChatMessage note = history[index];
        if (!HistoryHandoff.IsNote(note)) return; //没有交接文档时的兜底:SupplyStartIndex 无 note 返回 0
        if (IsRendered(note)) return; //已经画过就不再画
        Append(history, index, index + 1, liveTail: true);
    }

}
