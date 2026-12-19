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
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils.Tools;
using UiharuMind.Shared.Windows;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 思考卡：流式增量进缓冲，上屏走节拍泵，收尾才渲染全文。入口：Append / Flush / ShowFullText
/// </summary>
/// <summary>
/// 思考过程条目(默认折叠,弱化展示)
/// </summary>
public partial class ThinkingItem : ConversationItemBase, IStreamFlushTarget, ILiveText
{
    private readonly StringBuilder _buffer = new();
    private readonly object _bufferGate = new(); //追加来自推理线程,冲刷在 UI 线程,两边都要过锁
    private readonly long _startTicks = Stopwatch.GetTimestamp(); //本段思考开始时刻(live provisional 显示用,单调时钟)

    /// <summary>
    /// 流式期间上屏的预览长度上限。展开的思考段每 150ms 把累积全文重设给 TextBlock,
    /// 全量文本重排成本随长度二次增长——思考一长(实测单段能到几十万字符)就把 UI 线程拖死,
    /// 表现为"思考过长直接断开且无报错"。预览截断把每次上屏的文本量钉在常数,段落收尾才渲染全文。
    /// </summary>
    private const int StreamingPreviewChars = 512;

    /// <summary>
    /// UI 侧上屏间隔。思考流是全场最高频、最低价值的一路,而每次把累积全文重设给
    /// TextBlock 都要一次全量文本重排,成本随长度二次增长——本地模型下子代理思考几千 token
    /// 就足以把界面拖住。~7Hz 仍然"看得见它在想",重排次数却降两个数量级。
    /// 节拍由 <see cref="StreamFlushPump"/> 统一给,尾巴由 <see cref="Flush"/> 保证不丢。
    /// </summary>
    public int FlushIntervalMs => 50;

    [ObservableProperty] private bool _isExpanded;

    /// <inheritdoc />
    public override bool IsHeightStable => IsDone;

    /// <summary>标题栏统计,如「2.4s · 1,234 字 · 514 字/秒」;收尾(Flush)前为空</summary>
    [ObservableProperty] private string _statsText = string.Empty;

    /// <summary>流式预览是否已截断(截断时卡片上出现「查看全文」按钮)</summary>
    [ObservableProperty] private bool _isPreviewTruncated;

    /// <summary>
    /// 思考没给正文：闭源模型（部分闭源模型）只回密文或只报计数，正文压根不存在。
    /// 这种卡不展开、不报字数，标题栏只报耗时与服务端报的思考 token
    /// （<see cref="ReasoningTokens"/>）——「0 字」是编出来的假数，token 不是。
    /// </summary>
    [ObservableProperty] private bool _isContentUnavailable;

    /// <summary>服务端为这一段报的思考 token；只有没有正文的卡才有（有正文时报的是字数）</summary>
    public long ReasoningTokens { get; set; }

    /// <summary>
    /// 全文增量订阅者及其「已消费到的缓冲长度」（游标）。每人各记各的——
    /// 多个全文窗先后打开互不干扰：后开的窗口基线是打开那一刻，
    /// 先开的窗口照常收自己缺的那段，不会因为新订阅者出现而丢数据。
    /// 读写都只在 UI 线程（订阅发生在窗口打开，推送发生在节拍）。
    /// </summary>
    private readonly Dictionary<Action<string>, int> _contentSubscribers = new();

    /// <summary>
    /// 订阅全文增量并返回<b>订阅时刻的全量快照</b>。
    /// 读快照与设游标在锁内一次性完成——若增量落在快照之前，它已被包含在全量里；
    /// 落在订阅之后，会通过回调补上。窗口只需把返回值喂给全文控件，再等回调 append。
    /// </summary>
    /// <param name="handler">增量接收者（UI 线程调用）</param>
    /// <returns>当前全量文本</returns>
    public string SubscribeContent(Action<string> handler)
    {
        lock (_bufferGate)
        {
            _contentSubscribers[handler] = _buffer.Length;
            return _buffer.ToString();
        }
    }

    /// <summary>退订全文增量</summary>
    /// <param name="handler">与订阅时相同的委托</param>
    public void UnsubscribeContent(Action<string> handler)
    {
        _contentSubscribers.Remove(handler);
    }

    string ILiveText.Subscribe(Action<string> onAppend) => SubscribeContent(onAppend);

    void ILiveText.Unsubscribe(Action<string> onAppend) => UnsubscribeContent(onAppend);

    /// <summary>取缓冲全文快照(任意线程可调,取的是当下值)</summary>
    public string CurrentText
    {
        get
        {
            lock (_bufferGate) return _buffer.ToString();
        }
    }

    /// <summary>
    /// 追加一段流式增量
    /// </summary>
    /// <param name="delta">增量文本</param>
    public void Append(string delta)
    {
        lock (_bufferGate) _buffer.Append(delta);
        StreamFlushPump.Request(this);
    }

    /// <summary>
    /// 立即把缓冲同步到 <see cref="ConversationItemBase.Message"/>(段落收尾时调用)。
    /// 收尾语义:赋<b>全文</b>,此时只重排一次,可接受
    /// </summary>
    public void Flush()
    {
        if (IsStatsFrozen) return; //回放冻结:存档值已定,收尾重算只会把它抹成 0.1s
        string text;
        int fullLen;
        // 取快照再赋值:赋值会引发绑定与布局,不该攥着锁做
        lock (_bufferGate)
        {
            string full = _buffer.ToString();
            fullLen = full.Length;
            // 思考完毕后的正常展开也走同一套截断:超限时上截断预览而非全文,
            // 避免几十万字内联进卡片把 UI 拖死。全文阅读走「查看全文」窗(ShowFullText)
            text = IsTruncated(fullLen) ? BuildTruncatedPreview(fullLen) : full;
        }

        Message = text;
        NotifyContentChanged(); //收尾补上最后一段增量;没有订阅者时零成本
        // 先定格快照再刷新：UpdateStats 读的是这份快照，收尾之后再补 token 也不会把耗时重算成「建卡至今」
        _closedElapsed = LiveElapsed;
        _closedChars = fullLen;
        if (_statsSource == EStatsSource.Live) _statsSource = EStatsSource.Timed; //再收一次尾不撤销已认领的存档
        UpdateStats(fullLen, isFinal: true); //统计用全文长度,不随截断预览缩水
        IsPreviewTruncated = IsTruncated(fullLen); //超限的长思考收尾后仍保留「查看全文」入口
    }

    /// <inheritdoc />
    // 流式上屏:只赋<b>头部</b>截断预览,把重排成本钉在常数。全文等收尾(Flush)再上。
    // 为什么锚在头部而不是尾部:尾窗每次滑动,卡片高度随行数逐拍跳——就是"高低起伏"闪烁的根源。
    // 头部起点钉在 0,内容逐拍不变,高度稳定;想看最新与全量去全文窗(ShowFullText),按增量追着流走。
    void IStreamFlushTarget.FlushForDisplay()
    {
        if (IsStatsFrozen) return; //回放冻结:泵的延迟冲刷不能盖掉存档值
        // 没有正文的卡没人 Append，靠这拍自续；收尾（IsDone）后不再续，泵空了自停
        if (IsContentUnavailable && !IsDone) StreamFlushPump.Request(this);
        string text;
        int len;
        lock (_bufferGate)
        {
            len = _buffer.Length;
            text = IsTruncated(len) ? BuildTruncatedPreview(len) : _buffer.ToString();
        }

        Message = text;
        NotifyContentChanged(); //收尾补上最后一段增量;没有订阅者时零成本
        IsPreviewTruncated = IsTruncated(len);
        // 统计节流:首秒内跟着节拍走（0.1→0.9 顺滑跳，冻住一整秒看着像流停了），
        // 1 秒后 1s 一跳（与工具卡跑表同一口径，显示侧都取整，不会满屏 1.1s）。
        // 正文预览不受影响——它是头部锚定的,本来就不跳。
        DateTime now = DateTime.Now;
        if (LiveElapsed >= TimeSpan.FromSeconds(1) && now - _lastStatsAt < TimeSpan.FromSeconds(1)) return;
        // 与 Flush 同样地锁外赋值:属性变更会引发绑定与布局,不该攥着锁做
        UpdateStats(len);
    }

    /// <summary>
    /// 是否需要对上屏文本做截断。流式(FlushForDisplay)与收尾(Flush)共用同一个判断——
    /// 只要超过预览上限就算截断，卡片据此显示「查看全文」入口。
    /// </summary>
    /// <param name="len">缓冲长度</param>
    /// <returns>超限返回 true</returns>
    private static bool IsTruncated(int len) => len > StreamingPreviewChars;

    /// <summary>
    /// 构建截断预览：头部锚定 + 本地化截断提示。
    /// 头部起点钉在 0,内容逐拍不变,高度稳定;想看最新与全量去全文窗(ShowFullText)。
    /// 必须在持有 <see cref="_bufferGate"/> 时调用(内部要读 buffer)。
    /// 文案统一为「已截断」,流式中与收尾后都成立,不引入时态。
    /// </summary>
    /// <param name="len">缓冲长度(已确认 &gt; <see cref="StreamingPreviewChars"/>)</param>
    /// <returns>上屏的截断文本</returns>
    private string BuildTruncatedPreview(int len)
    {
        return _buffer.ToString(0, StreamingPreviewChars) +
               "\n" + string.Format(Loc.Text(LangKey.AgentThinkingTruncatedFormat), len.ToString("N0"));
    }

    /// <summary>
    /// 把自各订阅者游标以来的增量推给订阅者并推进游标（只在 UI 线程调用）。
    /// 没有任何订阅者时直接返回，不掏 buffer。
    /// </summary>
    private void NotifyContentChanged()
    {
        List<(Action<string> Handler, string Delta, int NewCursor)>? deliveries = null;
        lock (_bufferGate)
        {
            if (_contentSubscribers.Count == 0) return;
            int len = _buffer.Length;
            foreach (KeyValuePair<Action<string>, int> subscriber in _contentSubscribers)
            {
                int start = subscriber.Value;
                if (start >= len) continue;
                deliveries ??= [];
                deliveries.Add((subscriber.Key, _buffer.ToString(start, len - start), len));
            }
        }

        if (deliveries == null) return;
        foreach ((Action<string> handler, string delta, int cursor) in deliveries)
        {
            try
            {
                handler(delta);
            }
            finally
            {
                // 回调执行期间可能已退订(如用户点关闭,OnPreClose 里退订)——
                // 此时不该把游标写回去,否则退订被抵消,关了的窗口继续收增量
                if (_contentSubscribers.ContainsKey(handler))
                {
                    _contentSubscribers[handler] = cursor;
                }
            }
        }
    }

    /// <summary>刷新标题栏的耗时、字符数与速度(流式期间受节拍节流,收尾为准)</summary>
    /// <param name="charCount">缓冲里的字符数</param>
    private void UpdateStats(int charCount, bool isFinal = false)
    {
        StatsText = FormatStats(DisplayElapsed, charCount, isFinal, ReasoningTokens);
        _lastStatsAt = DateTime.Now;
    }

    /// <summary>本段思考开始至今的耗时（live provisional 显示用；存档以历史里的为准）</summary>
    private TimeSpan LiveElapsed => Stopwatch.GetElapsedTime(_startTicks);

    /// <summary>
    /// 显示用的耗时：还在流就用墙钟，收尾之后用收尾那一刻的快照。
    ///
    /// 收尾后的卡可能已经挂了几小时（服务端报的 token 迟到、泵里还排着一次刷新），
    /// 拿墙钟重算就成了「建卡至今」的假数——实机看过 4h 的「思考耗时」。
    /// </summary>
    private TimeSpan DisplayElapsed => _statsSource == EStatsSource.Live ? LiveElapsed : _closedElapsed;

    /// <summary>
    /// 开始 live 跑表。有正文的卡靠增量驱动上屏泵，没有正文的卡没有增量——建卡时踢一脚，
    /// 之后每拍自续（与工具卡同一路），收尾（<see cref="ConversationItemBase.IsDone"/>）即停。
    /// </summary>
    internal void BeginLiveTiming() => StreamFlushPump.Request(this);

    /// <summary>停止 live 跑表（卡被摘掉或清场时调），泵空了自动停</summary>
    internal void StopTiming() => StreamFlushPump.Remove(this);


    /// <summary>
    /// 耗时显示格式:1 分钟内给秒(带一位小数),1 小时内给分+秒,更久给时+分。
    /// 思考段短则几秒、长则几十分钟,统一给到秒级就够了。
    /// 工具卡的耗时与它同一口径（<c>ToolCallItem</c> 复用这里，不另写一套）。
    /// </summary>
    /// <param name="span">耗时</param>
    /// <returns>显示文本</returns>
    internal static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m {span.Seconds}s";
        return $"{span.TotalSeconds:0.#}s";
    }

    /// <summary>打开全文(卡片上的「查看全文」按钮):文本窗只读跟读,跟着流走,默认按 Markdown 渲染</summary>
    [RelayCommand]
    private void ShowFullText()
    {
        TextFileWindow.ShowLive(Loc.Text(LangKey.AgentThinking), this);
    }
}
