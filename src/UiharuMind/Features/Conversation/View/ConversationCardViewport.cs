/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Shared.Controls;

namespace UiharuMind.Features.Conversation.View;

/// <summary>
/// 会话流的视口带：滚远一屏以外的<b>整张卡片</b>收成等高空占位，视口内的当场装回来并转出 markdown
/// （见 ADR 0041）。
///
/// <para><b>为什么收整张卡而不只收正文。</b>正文那棵树只占一张卡的一半——实测 60 条的会话，
/// 只卸正文能把整表从 3663 个可视对象压到 2343，剩下的 2343 全是卡片外壳
/// （头像、时间戳、气泡边框、操作行，每张约 39 个）。而外壳这一半对每种卡片都得单独接一遍入口，
/// 收整张卡则一次覆盖文本卡/工具卡/思考卡/审批卡，还省掉了「气泡自己维护一套卸载状态机」
/// 那份复杂度（那套状态机正是「用户消息滚回来变空白」那个缺陷的来源）。</para>
///
/// <para><b>等高仍是唯一的验收口径。</b>容器（<see cref="ContentPresenter"/>）在竖排里横向本来就拉满，
/// 所以只有高度需要钉住；钉的是<b>刚刚量到的</b>那个高度，Extent 因此一分不动，
/// 跟底、滚到顶续窗、前插补偿三条路径一行都不用改。</para>
///
/// <para><b>按容器走，不翻整棵树。</b>会话流没有虚拟化，整表可以有几千个可视对象，
/// 而一次滚动会清扫很多次。容器只有条目数那么多；容器里那个气泡认准一次就记下来。</para>
/// </summary>
internal sealed class ConversationCardViewport
{
    /// <summary>
    /// 上下各留几屏缓冲再动手。贴着视口边缘卸载，轻微滚动就会来回拆建，而重建是要钱的
    /// </summary>
    private const double BufferScreens = 1.0;

    /// <summary>重量的批大小：每批约十几张卡，排到下一个 Loaded 任务，让渲染与输入有机会插进来</summary>
    private const int RemeasureBatchSize = 12;

    /// <summary>单次 Sweep 最多为量高度而转档几张下方的新卡；超出的先留纯文本壳，等下一次清扫</summary>
    private const int SweepRealizeBudget = 12;

    private readonly ScrollViewer _viewer;
    private readonly ItemsControl _list;
    private readonly Dictionary<Control, SimpleMarkdownViewer?> _bubbles = new(); //容器 -> 它那个气泡(非文本卡记 null)
    private readonly Dictionary<ContentPresenter, object> _unloaded = new(); //占位中的容器 -> 它原来的条目
    private readonly List<ContentPresenter> _toUnload = new(); //本轮待卸载的容器（复用，滚动时每帧都可能跑）
    private readonly List<ContentPresenter> _remeasureQueue = new(); //待重量的占位（分批处理）
    private readonly List<ContentPresenter> _remeasureBatch = new(); //当前批（复用）
    private int _remeasureGeneration; //每次重新重量自增：旧的排队批次据此让位

    /// <summary>当前有没有占位卡（没有就不必排占位重量）</summary>
    internal bool HasPlaceholders => _unloaded.Count > 0;

    /// <summary>完成一次占位重量的累计次数（测试等重量真正发生用）</summary>
    internal int RemeasureVersion { get; private set; }

    /// <param name="viewer">会话流的滚动容器</param>
    /// <param name="list">消息列表</param>
    public ConversationCardViewport(ScrollViewer viewer, ItemsControl list)
    {
        _viewer = viewer;
        _list = list;
        _list.ContainerClearing += OnContainerClearing;
    }

    /// <summary>
    /// 清扫一遍：滚远的卡片收成占位，视口内的装回来并把 markdown 转出来。
    /// 没有前半件的话，一窗卡片滚过一遍就全部实化在那里不走了
    /// </summary>
    public void Sweep()
    {
        double viewportHeight = _viewer.Viewport.Height;
        if (viewportHeight <= 0) return;

        double far = viewportHeight * BufferScreens;
        bool reloaded = false;
        bool measured = false;
        int realizeBudget = SweepRealizeBudget;
        _toUnload.Clear();
        foreach (ContentPresenter container in Containers())
        {
            if (!TryGetBand(container, out double top, out double bottom)) continue;

            if (bottom < -far || top > viewportHeight + far)
            {
                // 已经是占位，或高度还没定型（流式文本/思考、运行中或结果未回的工具卡、待决审批）的卡不动
                if (container.Content is not ConversationItemBase { IsHeightStable: true }) continue;
                // 上方越过、还没转过 markdown 的卡不强转：转档会改高度、把当前视口内容整体推走。
                // 留作纯文本壳（没有 markdown 树），等它第一次进视口转档后，下次滚远再按 markdown 高度收
                if (bottom < -far && NeedsMarkdownMeasure(container)) continue;
                // 视口外的新卡（下方追加）可能还没按 markdown 量过（此刻是纯文本兜底高度），先转出来再量，
                // 否则钉住的占位高度对不上滚回来时的真实高度，Extent 会跳。
                // 单次清扫限预算：批量补画时超出的先留纯文本壳，等下一次清扫再收，避免一帧集中转档
                if (NeedsMarkdownMeasure(container))
                {
                    if (realizeBudget <= 0) continue;
                    realizeBudget--;
                }

                measured |= EnsureMarkdownMeasured(container);
                _toUnload.Add(container);
            }
            else if (bottom >= 0 && top <= viewportHeight)
            {
                reloaded |= Reload(container);
            }
        }

        if (measured) _viewer.UpdateLayout(); // 按 markdown 真实高度量过再钉
        foreach (ContentPresenter container in _toUnload)
        {
            // 转成 markdown 后高度可能变化，重新判一次是否仍在缓冲区之外
            if (!TryGetBand(container, out double top, out double bottom)) continue;
            if (bottom < -far || top > viewportHeight + far) Unload(container);
        }

        // 刚装回来的卡片此刻只是个 Content,视觉树要等一次布局才长出来。先让它落地,
        // 紧接着把视口里的 markdown 当场转掉——否则用户会先看到一帧原文再变 markdown
        if (reloaded) _viewer.UpdateLayout();
        RealizeVisible();
    }

    /// <summary>
    /// 列表宽度或纯文本档变了之后重新量占位高度：占位钉的是旧口径下量到的高度，文本重排后会偏。
    /// 按小批分帧处理（<see cref="RemeasureBatchSize"/>），避免一次性把整窗实体化+转档+两次全量布局
    /// 阻塞界面。每批把占位临时装回、按 markdown 量到新高度，再由清扫按新高度收回。
    /// 文本卡要先转回 markdown 再量，否则量到的是纯文本兜底高度
    /// </summary>
    public void RemeasurePlaceholders()
    {
        if (_unloaded.Count == 0) return;
        _remeasureQueue.Clear();
        _remeasureQueue.AddRange(_unloaded.Keys);
        int generation = ++_remeasureGeneration;
        RemeasureNextBatch(generation);
    }

    private void RemeasureNextBatch(int generation)
    {
        if (generation != _remeasureGeneration) return;
        _remeasureBatch.Clear();
        while (_remeasureQueue.Count > 0 && _remeasureBatch.Count < RemeasureBatchSize)
        {
            ContentPresenter container = _remeasureQueue[^1];
            _remeasureQueue.RemoveAt(_remeasureQueue.Count - 1);
            if (Reload(container)) _remeasureBatch.Add(container);
        }

        if (_remeasureBatch.Count > 0)
        {
            _viewer.UpdateLayout(); // 模板先长出来
            bool measured = false;
            foreach (ContentPresenter container in _remeasureBatch)
            {
                measured |= EnsureMarkdownMeasured(container);
            }

            if (measured) _viewer.UpdateLayout(); // 按 markdown 真实高度量
            // 只收本批：其余容器要么还是旧占位、要么已经装回，交给正常的滚动/追加清扫
            UnloadFar(_remeasureBatch);
        }

        if (_remeasureQueue.Count > 0)
        {
            Dispatcher.UIThread.Post(() => RemeasureNextBatch(generation), DispatcherPriority.Loaded);
            return;
        }

        RemeasureVersion++;
    }

    /// <summary>作废排队中的占位重量（切换会话、控件卸载时调），已排的批次会自己让位</summary>
    public void CancelRemeasure()
    {
        _remeasureGeneration++;
        _remeasureQueue.Clear();
        _remeasureBatch.Clear();
    }

    /// <summary>把给定容器里已经落在缓冲区外的那些收成占位（重量批次用，不扫全表）</summary>
    private void UnloadFar(List<ContentPresenter> containers)
    {
        double viewportHeight = _viewer.Viewport.Height;
        if (viewportHeight <= 0) return;
        double far = viewportHeight * BufferScreens;
        foreach (ContentPresenter container in containers)
        {
            if (!TryGetBand(container, out double top, out double bottom)) continue;
            if (bottom < -far || top > viewportHeight + far) Unload(container);
        }
    }

    /// <summary>文本卡还没按 markdown 量过（需要先转档才能量到真实高度）</summary>
    private bool NeedsMarkdownMeasure(ContentPresenter container) =>
        ResolveBubble(container) is { IsMarkdownRealized: false } bubble && bubble.IsPlaintext != true;

    /// <summary>文本卡还没按 markdown 量过时当场转出来，返回是否真的转了（调用方据此决定要不要再排一次版）</summary>
    private bool EnsureMarkdownMeasured(ContentPresenter container)
    {
        if (ResolveBubble(container) is not { IsMarkdownRealized: false } bubble) return false;
        if (bubble.IsPlaintext == true) return false;
        return bubble.RealizeNow();
    }

    /// <summary>
    /// 把此刻落在视口内、还没转 markdown 的气泡当场转掉。
    ///
    /// 不走 <c>SimpleMarkdownViewer</c> 的排队机制：那个队列靠视口通知填充，而视口通知的
    /// 处理器是在气泡 <c>OnLoaded</c> 时订阅的——列表刚建出来时气泡还没 <c>Loaded</c>，
    /// 队列因此是空的，这一屏就会退回逐帧放行，表现为先显示原文再变 markdown。
    /// 这里直接按几何判断，不依赖任何事件时序。
    /// </summary>
    /// <returns>真的转了至少一个返回 true</returns>
    public bool RealizeVisible()
    {
        double viewportHeight = _viewer.Viewport.Height;
        if (viewportHeight <= 0) return false;

        bool realizedAny = false;
        foreach (ContentPresenter container in Containers())
        {
            if (!TryGetBand(container, out double top, out double bottom)) continue;
            if (bottom < 0 || top > viewportHeight) continue;

            SimpleMarkdownViewer? bubble = ResolveBubble(container);
            if (bubble != null && bubble.RealizeNow()) realizedAny = true;
        }

        return realizedAny;
    }

    /// <summary>
    /// 卡片整棵丢掉，只留一个等高空占位。
    /// <c>Content = null</c> 之后 <see cref="ContentPresenter"/> 会在下一次布局里把子树摘掉并丢弃
    /// </summary>
    private void Unload(ContentPresenter container)
    {
        if (_unloaded.ContainsKey(container)) return;

        object? item = container.Content;
        if (item == null) return;

        // 高度还没定型的卡不卸：占位钉的是量到那一刻的高度，后面内容一变就对不上
        if (item is ConversationItemBase { IsHeightStable: false }) return;

        double height = container.Bounds.Height;
        if (height <= 0) return; //没量到几何,拆了就没法等高占位

        _unloaded[container] = item;
        container.Height = height;
        container.Content = null;
        // 缓存攥着气泡会把整棵 markdown 树一起留住——卸载就白卸了；装回时 ResolveBubble 会重新认。
        // 非文本卡缓存的 null 保留：那是「这棵子树里没有气泡」的结论，重装不必再翻一遍
        if (_bubbles.TryGetValue(container, out SimpleMarkdownViewer? bubble) && bubble != null)
            _bubbles.Remove(container);
    }

    /// 装回卡片：模板重新实例化一份。返回是否真的装回了（调用方据此决定要不要补一次布局）
    private bool Reload(ContentPresenter container)
    {
        if (!_unloaded.Remove(container, out object? item)) return false;

        container.Content = item;
        container.ClearValue(Layoutable.HeightProperty); //占位高度让位给真实高度
        return true;
    }

    private void OnContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        _bubbles.Remove(e.Container);
        if (e.Container is ContentPresenter presenter) _unloaded.Remove(presenter);
    }

    /// 容器相对 <c>Viewer</c> 的上下沿。这一步换算已经把滚动偏移算进去了
    private bool TryGetBand(Visual target, out double top, out double bottom)
    {
        top = 0;
        bottom = 0;
        Point? topLeft = target.TranslatePoint(default, _viewer);
        if (topLeft == null) return false;

        top = topLeft.Value.Y;
        bottom = top + target.Bounds.Height;
        return true;
    }

    private IEnumerable<ContentPresenter> Containers()
    {
        foreach (Control? container in _list.GetRealizedContainers())
        {
            if (container is ContentPresenter presenter) yield return presenter;
        }
    }

    /// <summary>
    /// 容器里那个气泡，认过一次就记住。工具卡/思考卡这类没有气泡的记成 null，
    /// 一样不再往里翻——它们恰恰是最深的那几棵树。
    ///
    /// 记下来的实例掉出视觉树（卡片重建过）就重认；模板还没长出来则这一轮先当它没有，
    /// 不把一个过早的 null 记死
    /// </summary>
    private SimpleMarkdownViewer? ResolveBubble(Control container)
    {
        if (_bubbles.TryGetValue(container, out SimpleMarkdownViewer? cached) &&
            (cached == null || cached.IsAttachedToVisualTree()))
        {
            return cached;
        }

        if (container.GetVisualChildren().FirstOrDefault() == null) return null;

        SimpleMarkdownViewer? bubble = container.GetVisualDescendants().OfType<SimpleMarkdownViewer>().FirstOrDefault();
        _bubbles[container] = bubble;
        return bubble;
    }
}
