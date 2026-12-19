/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Shared.Utils.Tools;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 交接的两态：整理中的占位（<see cref="HandoffWritingItem"/>）与写完的文档卡（<see cref="HandoffItem"/>）
/// </summary>
/// <summary>
/// 正在整理交接文档的会话内占位。不配对任何历史消息（<c>SourceMessage</c> 为空），
/// 因此不会参与对账判定；整理完成由 <c>HandoffItem</c>（或错误条目）替换它。
/// </summary>
public partial class HandoffWritingItem : ConversationItemBase, IStreamFlushTarget
{
    private readonly long _startTicks = Stopwatch.GetTimestamp(); //整理开始时刻（live 计时用，单调时钟）

    private int _outputTokens; //已写出的 token 数（估算），驱动方在流式过程中报；0 表示还没报过

    /// <inheritdoc />
    public override bool IsHeightStable => false;

    /// <summary>进行中耗时（如「3s」），随跑表 1 秒一跳；与工具卡同一路呈现（向下取整到整秒，避免节拍晚到带来的 1.1s、2.2s）</summary>
    [ObservableProperty] private string _timeText = string.Empty;

    /// <summary>进行中已写出的量（如「1.2k token」），与耗时同一拍上屏；还没报过时为空（不显示）</summary>
    [ObservableProperty] private string _tokenText = string.Empty;

    /// <summary>跑表节拍：与思考段/工具卡统一，1 秒一跳</summary>
    public int FlushIntervalMs => 1000;

    /// <summary>
    /// 记下流式进度。可从任意线程调：只写一个整数，上屏交给跑表——
    /// 每来一块就动一次布局的话，这一发几十上百块会把会话流刷得直抖
    /// </summary>
    /// <param name="tokens">累计已写出的 token 数（估算）</param>
    internal void ReportOutputTokens(int tokens) => _outputTokens = tokens;

    /// <summary>开始 live 跑表（占位卡挂上时调）。只排一次节拍，之后每拍自续</summary>
    internal void BeginLiveTiming() => StreamFlushPump.Request(this);

    /// <summary>停止 live 跑表（占位卡收掉或清场时调），泵空了自动停</summary>
    internal void StopTiming() => StreamFlushPump.Remove(this);

    void IStreamFlushTarget.FlushForDisplay()
    {
        // 与工具卡同一路：live 跑表向下取整到整秒，否则节拍晚到几十~上百毫秒会稳定多出小数（1.1s、2.2s）
        TimeText = ToolCallItem.FormatLiveDuration(Stopwatch.GetElapsedTime(_startTicks));
        TokenText = _outputTokens > 0 ? $"{TurnUsageLedger.Format(_outputTokens)} token" : string.Empty;
        StreamFlushPump.Request(this); //跑着就续下一拍；收掉后不再续
    }
}

/// <summary>
/// 交接文档条目。压缩是会丢信息的操作，悄悄发生比丢信息本身更糟——
/// 显示出来，既能让人知道「模型从这里往前看不见了」，也能当场发现文档写砸了。
/// 默认折叠：它通常很长，展开是查证用的，不该挤占正常对话。
/// </summary>
public partial class HandoffItem : ConversationItemBase
{
    /// <summary>是否展开</summary>
    [ObservableProperty] private bool _isExpanded;

    /// <summary>是否清空记忆提示卡（<c>/clear</c>）；标题与交接文档卡区分，见 ConversationView 模板</summary>
    [ObservableProperty] private bool _isClear;

    /// <summary>整理耗时（如「3.2s」），与工具卡同一路呈现；旧存档没有这个数时为空（不显示）</summary>
    [ObservableProperty] private string _durationText = string.Empty;
}
