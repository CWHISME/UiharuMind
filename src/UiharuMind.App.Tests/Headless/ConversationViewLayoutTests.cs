using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Shared.Controls;
using UiharuMind.App.Tests.TestDoubles;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 会话流的<b>真实排版</b>：模板、容器实体化与裁剪带来的收益，都在这里量。
///
/// 这一层是纯逻辑测试够不着的那一半。<c>ConversationItemWindowTrimmer</c> 的单元测试
/// 只能回答「集合被裁到几条」，回答不了「界面因此少排了多少东西」——而那才是
/// 「切回一个长会话卡半秒」的直接成因（会话流<b>没有虚拟化</b>，留多少条目就排多少条目）。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class ConversationViewLayoutTests(ITestOutputHelper output)
{
    private const double WindowWidth = 900;
    private const double WindowHeight = 700;

    /// <summary>
    /// 造一屏混合条目：一次真实的助手回复就是「思考段 + 正文 + 若干工具卡」，
    /// 只堆纯文本气泡量不出工具卡那一份排版成本
    /// </summary>
    /// <param name="count">条目数</param>
    /// <returns>条目列表</returns>
    private static List<ConversationItemBase> MixedItems(int count)
    {
        List<ConversationItemBase> items = new(count);
        for (int i = 0; i < count; i++)
        {
            ConversationItemBase item = (i % 4) switch
            {
                0 => ConversationItemFactory.CreateUser($"请看第 {i} 步"),
                1 => new ThinkingItem { Message = $"想一想 {i}", IsDone = true },
                2 => new ToolCallItem
                {
                    CallId = $"call-{i}",
                    ToolName = "Read",
                    ArgumentSummary = $"src/file{i}.cs",
                    ResultText = string.Join('\n', Enumerable.Range(0, 20).Select(x => $"line {x}")),
                    IsRunning = false,
                },
                _ => new TextConversationItem(false) { SenderName = "助手", Message = $"第 {i} 步完成。" },
            };

            item.SourceMessage = new ChatMessage(i % 4 == 0 ? ChatRole.User : ChatRole.Assistant, $"m{i}");
            items.Add(item);
        }

        return items;
    }

    /// <param name="vm">视图模型</param>
    /// <returns>已显示并完成首次排版的窗口</returns>
    private static (Window Window, ConversationView View) ShowView(ConversationViewModel vm)
    {
        ConversationView view = new() { DataContext = vm };
        Window window = new() { Width = WindowWidth, Height = WindowHeight, Content = view };
        window.Show();
        window.UpdateLayout();
        return (window, view);
    }

    /// <summary>
    /// 造一批够长的 markdown 回复。<b>带代码块</b>：真实回复里代码块才是最重的那块视觉树
    /// （边框 + 语言标签 + 两个按钮 + 滚动容器），只堆段落量不出卸载的收益——
    /// markdown 的段落是 Inline，根本不是可视对象。
    /// </summary>
    /// <param name="count">条目数</param>
    /// <returns>条目列表</returns>
    private static List<ConversationItemBase> MarkdownItems(int count)
    {
        List<ConversationItemBase> items = new(count);
        for (int i = 0; i < count; i++)
        {
            string body = $"## 第 {i} 步\n\n" +
                          string.Join("\n\n", Enumerable.Range(0, 4)
                              .Select(x => $"这是第 {i} 条消息的第 {x} 段正文，写长一点好让气泡有真实高度。")) +
                          $"\n\n```csharp\nvar x{i} = Compute({i});\nConsole.WriteLine(x{i});\n```\n";

            TextConversationItem item = new(false) { SenderName = "助手", Message = body };
            item.SourceMessage = new ChatMessage(ChatRole.Assistant, body);
            items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// 一问一答各 <paramref name="rounds"/> 条。用户气泡与助手走同一套 markdown 渲染
    /// （见 TextMessageCardView 的 IsPlaintext 绑定：只看页面级开关），
    /// 只堆助手回复量不到那一档
    /// </summary>
    /// <param name="rounds">问答轮数</param>
    /// <returns>条目列表</returns>
    private static List<ConversationItemBase> DialogueItems(int rounds)
    {
        List<ConversationItemBase> answers = MarkdownItems(rounds);
        List<ConversationItemBase> items = new(rounds * 2);
        for (int i = 0; i < rounds; i++)
        {
            string ask = $"第 {i} 个问题：" + string.Concat(Enumerable.Repeat("写长一点好让气泡有真实高度。", 6));
            ConversationItemBase user = ConversationItemFactory.CreateUser(ask);
            user.SourceMessage = new ChatMessage(ChatRole.User, ask);
            items.Add(user);
            items.Add(answers[i]);
        }

        return items;
    }

    /// <summary>此刻落在视口里的气泡</summary>
    private static List<SimpleMarkdownViewer> BubblesInViewport(Visual root)
    {
        ScrollViewer viewer = Viewer(root);
        double viewportHeight = viewer.Viewport.Height;
        List<SimpleMarkdownViewer> result = new();
        foreach (SimpleMarkdownViewer bubble in Bubbles(root))
        {
            Point? topLeft = bubble.TranslatePoint(default, viewer);
            if (topLeft == null) continue;

            double top = topLeft.Value.Y;
            if (top + bubble.Bounds.Height >= 0 && top <= viewportHeight) result.Add(bubble);
        }

        return result;
    }

    /// <summary>控件里此刻真看得见的文字。markdown 渲染出来的字在 Inlines 上，不在 Text 上</summary>
    private static string VisibleText(Visual root)
    {
        StringBuilder text = new();
        foreach (TextBlock block in root.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!block.IsVisible) continue;

            text.Append(block.Text);
            if (block.Inlines == null) continue;
            foreach (Inline inline in block.Inlines)
                if (inline is Run run) text.Append(run.Text);
        }

        return text.ToString();
    }

    /// <summary>会话流那个滚动容器</summary>
    private static ScrollViewer Viewer(Visual root) =>
        root.GetVisualDescendants().OfType<ScrollViewer>().First(x => x.Name == "Viewer");

    /// <summary>所有气泡正文控件</summary>
    private static List<SimpleMarkdownViewer> Bubbles(Visual root) =>
        MessageList(root).GetVisualDescendants().OfType<SimpleMarkdownViewer>().ToList();

    /// <summary>把排队与后台任务跑完，再排一次版</summary>
    private static void Settle(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            window.UpdateLayout();
        }
    }

    /// <summary>取会话流那个列表控件（视图里还有别的 ItemsControl，按名字认）</summary>
    private static ItemsControl MessageList(Visual root) =>
        root.GetVisualDescendants().OfType<ItemsControl>().First(x => x.Name == "MessageList");

    /// <summary>已经实体化出容器的条目数</summary>
    private static int RealisedBubbles(Visual root) => MessageList(root).GetRealizedContainers().Count();

    /// <summary>
    /// 会话流<b>没有虚拟化</b>：有几个条目就实体化几个容器。
    ///
    /// 这条事实是整套裁剪口径的前提（<c>ConversationItemWindowTrimmer</c> 的两个上限、
    /// <c>HistoryWindow</c> 的首屏分批，全都因为它才存在）。哪天列表换成虚拟化的，
    /// 这个测试会红——那时该做的是回头把那些常数与注释一起改掉，而不是把它删了。
    /// </summary>
    [Fact]
    public void MessageList_RealisesEveryItem_BecauseItIsNotVirtualised() => HeadlessUi.Run(() =>
    {
        ConversationViewModel vm = new(new RecordingMessageService());
        foreach (ConversationItemBase item in MixedItems(40)) vm.Items.Add(item);

        (Window window, ConversationView view) = ShowView(vm);

        Assert.Equal(40, RealisedBubbles(view));
        window.Close();
    });

    /// <summary>
    /// 裁剪的收益要落在<b>视觉树</b>上，不只是集合上。
    ///
    /// 顺带把两档上限的排版耗时打出来：这两个数就是「切回会话卡多久」的量级，
    /// 也是 <c>DefaultBackgroundMaxItems</c> 取一屏量级的依据。
    /// </summary>
    [Fact]
    public void Trimming_ShrinksTheVisualTreeAndTheLayoutCost() => HeadlessUi.Run(() =>
    {
        ConversationViewModel vm = new(new RecordingMessageService());
        foreach (ConversationItemBase item in MixedItems(200)) vm.Items.Add(item);

        Stopwatch watch = Stopwatch.StartNew();
        (Window window, ConversationView view) = ShowView(vm);
        long longLayoutMs = watch.ElapsedMilliseconds;

        Assert.Equal(200, RealisedBubbles(view));
        double longExtent = view.GetVisualDescendants().OfType<ScrollViewer>().First().Extent.Height;

        // 裁到后台上限:集合一缩,容器与滚动区高度都得跟着缩
        while (vm.Items.Count > ConversationItemWindowTrimmer.DefaultBackgroundMaxItems) vm.Items.RemoveAt(0);
        watch.Restart();
        window.UpdateLayout();
        long trimmedLayoutMs = watch.ElapsedMilliseconds;

        int trimmed = RealisedBubbles(view);
        double trimmedExtent = view.GetVisualDescendants().OfType<ScrollViewer>().First().Extent.Height;

        output.WriteLine($"200 条:实体化 200 个容器,首次排版 {longLayoutMs}ms,滚动区 {longExtent:F0}px");
        output.WriteLine($"裁到 {trimmed} 条:重排 {trimmedLayoutMs}ms,滚动区 {trimmedExtent:F0}px");

        Assert.Equal(ConversationItemWindowTrimmer.DefaultBackgroundMaxItems, trimmed);
        Assert.True(trimmedExtent < longExtent);
        window.Close();
    });

    /// <summary>
    /// 滚远的<b>整张卡片</b>收成<b>等高</b>占位：视觉树垮下去，而滚动区高度一分不动。
    ///
    /// 「等高」是这条路子与真·虚拟化的全部区别，也是唯一的验收口径——Extent 一旦变了，
    /// 跟底、滚到顶续窗、前插补偿三条路径就全部跟着错位，那正是当初放弃虚拟化面板的原因
    /// （见 ADR 0041）。所以这里<b>先断言 Extent 不变</b>，再谈省了多少。
    /// </summary>
    [Fact]
    public void ScrollingFarAway_UnloadsCards_WithoutMovingTheExtent() => HeadlessUi.Run(() =>
    {
        ConversationViewModel vm = new(new RecordingMessageService()) { IsPlaintext = false };
        foreach (ConversationItemBase item in MarkdownItems(60)) vm.Items.Add(item);

        (Window window, ConversationView view) = ShowView(vm);
        ScrollViewer viewer = Viewer(view);

        // 全部转出来 = 用户「从头翻到尾」之后的状态,内存最高的那一刻。
        // 只排版、不跑后台队列:清扫是排在 Background 上的,跑了就量不到卸载前的样子
        foreach (SimpleMarkdownViewer bubble in Bubbles(view)) bubble.RealizeNow();
        window.UpdateLayout();

        double extentBefore = viewer.Extent.Height;
        int listBefore = MessageList(view).GetVisualDescendants().Count();
        int bodyBefore = Bubbles(view).Sum(x => x.GetVisualDescendants().Count());

        // 放清扫过去跑:此刻视口在顶部,底下那些都落在缓冲区之外
        Settle(window);

        double extentAfter = viewer.Extent.Height;
        int listAfter = MessageList(view).GetVisualDescendants().Count();
        int bodyAfter = Bubbles(view).Sum(x => x.GetVisualDescendants().Count());

        output.WriteLine($"全部实化:正文 {bodyBefore} / 整表 {listBefore} 个可视对象,滚动区 {extentBefore:F0}px");
        output.WriteLine($"清扫之后:正文 {bodyAfter} / 整表 {listAfter} 个可视对象,滚动区 {extentAfter:F0}px");

        // 滚动区分毫不动:这条错了,上面三条滚动路径就全错
        Assert.Equal(extentBefore, extentAfter, 1);

        // 整张卡都收掉了,不只是正文——外壳(头像/时间戳/气泡边框/操作行)那一半也在里头。
        // 门槛对着 ADR 0041 的实测数(整表 3663→363≈9.9%、正文 1860→155≈8.3%)留约两个百分点的余量:
        // 整表 12.5%、正文 10%。比「没坏」更贴 ADR 的收益承诺,又不至于被字体度量差异弄红
        Assert.True(listAfter * 8 < listBefore, $"视觉树没有显著变小:{listBefore} -> {listAfter}");
        Assert.True(bodyAfter * 10 < bodyBefore, $"正文视觉树没有显著变小:{bodyBefore} -> {bodyAfter}");

        // 容器一个不少:这是「不做面板虚拟化」的那一半,Extent 是真实测量值全靠它
        Assert.Equal(vm.Items.Count, MessageList(view).GetRealizedContainers().Count());
        window.Close();
    });

    /// <summary>
    /// 滚远再滚回来，内容得装得回来——<b>纯文本档也一样</b>。
    ///
    /// 这是上面那条的另一半，当初漏了：卸载把两个子块都收起来，控件宽度因此塌成 0，
    /// 被祖先裁出来的视口矩形恒为空，气泡自己那条「滚回来就装回」的通知<b>永远不会到</b>，
    /// 于是装回全靠宿主清扫。而清扫走的 <c>RealizeNow</c> 若只认 markdown 一档，
    /// 纯文本档就再也解不开卸载态，表现为滚远过的那条只剩一段等高空白。
    /// 用户气泡不再恒为纯文本档之后，纯文本那一半只在页面级开关勾上时才存在，
    /// 所以这里两档各滚一圈：先 markdown 档，再把开关勾上滚纯文本档。
    /// </summary>
    [Fact]
    public void ScrollingBack_ReloadsBubbles_PlaintextIncluded() => HeadlessUi.Run(() =>
    {
        ConversationViewModel vm = new(new RecordingMessageService()) { IsPlaintext = false };
        foreach (ConversationItemBase item in DialogueItems(30)) vm.Items.Add(item);

        (Window window, ConversationView view) = ShowView(vm);
        ScrollViewer viewer = Viewer(view);

        // 先全部转出来:等高占位保的是「量到过的真实高度」,拿没转过的兜底高度当基准量不出这条保证
        // ——那时的高度是纯文本兜底值,它变成 markdown 高度是实化本身带来的,与卸载无关
        foreach (SimpleMarkdownViewer bubble in Bubbles(view)) bubble.RealizeNow();
        window.UpdateLayout();
        double extentBefore = viewer.Extent.Height;
        Settle(window);

        // 到底再回顶:这一趟下来每个气泡都离开过视口一屏以上,也就都被卸载过
        viewer.Offset = new Vector(0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        Settle(window);
        viewer.Offset = new Vector(0, 0);
        Settle(window);

        List<SimpleMarkdownViewer> inViewport = BubblesInViewport(view);
        List<SimpleMarkdownViewer> blank = inViewport.Where(x => VisibleText(x).Length == 0).ToList();

        output.WriteLine($"回到顶部:视口内 {inViewport.Count} 个气泡,空白 {blank.Count} 个,滚动区 {viewer.Extent.Height:F0}px");

        Assert.NotEmpty(inViewport);
        Assert.Empty(blank);
        Assert.Equal(extentBefore, viewer.Extent.Height, 1);

        // 页面级开关勾上，全员切纯文本档：同样到底再回顶，回来也不该有空白。
        // 两档高度不同，滚动区不跨档比较，只看内容装没装回来。
        vm.IsPlaintext = true;
        Settle(window);
        viewer.Offset = new Vector(0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        Settle(window);
        viewer.Offset = new Vector(0, 0);
        Settle(window);

        List<SimpleMarkdownViewer> plainInViewport = BubblesInViewport(view);
        List<SimpleMarkdownViewer> plainBlank = plainInViewport.Where(x => VisibleText(x).Length == 0).ToList();

        output.WriteLine($"纯文本档回到顶部:视口内 {plainInViewport.Count} 个气泡,空白 {plainBlank.Count} 个");

        Assert.NotEmpty(plainInViewport);
        Assert.Empty(plainBlank);
        window.Close();
    });
}
