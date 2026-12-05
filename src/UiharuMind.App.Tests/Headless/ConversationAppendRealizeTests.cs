using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Shared.Controls;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 「新到的内容当场转成 markdown」的端到端：真实视图模型、真实控件、真实模板、真实几何。
///
/// 挡住的是这一类现象：内容到了、条目也画了，气泡却停在纯文本档等全局队列每帧放行一个，
/// 用户看到的就是先显示原文再变 markdown；一次补六七条时还会一帧一格地往上长。
/// 历史追加（子代理交回报告就走这条）、实时流、对账补画、整窗重放全都要靠它。
///
/// <b>只跑 <see cref="DispatcherPriority.Normal"/> 及以上</b>是本组测试的关键：全局转档队列与
/// 视口清扫都排在 Background，一律不放行——于是能转档就只可能是「条目集合变了」这条回调干的。
/// 放开 Background 的话，旧代码也会靠队列把转档补上，这组测试就变成空断言了。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class ConversationAppendRealizeTests
{
    private const double WindowWidth = 900;
    private const double WindowHeight = 700;

    /// <summary>追加一条：这一帧渲染之前它就该是 markdown，而不是先给一帧原文</summary>
    [Fact]
    public void AppendedItem_IsRealizedBeforeTheFrameRenders() => HeadlessUi.Run(() =>
    {
        ChatSession session = SessionManager.Instance.StartNewSession(AgentCharacter());
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            vm.OnSessionCreated(session); //订阅在这里挂上（见 ConversationSessionSignalsTests）
            Window window = Show(vm);
            FillPreviousContent(vm, window);

            vm.ItemSink.Add(Bubble("新到的一条"));
            window.UpdateLayout(); //让新容器实体化并量到几何

            Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);

            Assert.True(ViewerOf(window, "新到的一条").IsMarkdownRealized);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    });

    /// <summary>
    /// 一次补六七条：跟着底的那些全都要当场转掉，而不是只有紧接旧末尾的那一条。
    ///
    /// 自动跟底排在 <c>Loaded</c>，低于本回调的 <c>Normal</c>——不先把新内容带进视口的话，
    /// 补出来的那几条都在视口下方，要等贴底之后那次 Background 清扫，一帧一格地闪。
    /// </summary>
    [Fact]
    public void BatchAppend_FollowingTheBottom_RealizesAllOfThem() => HeadlessUi.Run(() =>
    {
        ChatSession session = SessionManager.Instance.StartNewSession(AgentCharacter());
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            vm.OnSessionCreated(session);
            Window window = Show(vm);
            FillPreviousContent(vm, window);

            for (int i = 0; i < 6; i++) vm.ItemSink.Add(Bubble($"批量第{i}条"));
            window.UpdateLayout();

            Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);

            for (int i = 0; i < 6; i++)
            {
                Assert.True(ViewerOf(window, $"批量第{i}条").IsMarkdownRealized, $"第 {i} 条应当已经转成 markdown");
            }
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    });

    private static CharacterData AgentCharacter() => new() { CharacterName = "realize", IsAgent = true };

    /// <summary>一条带 markdown 语法的新气泡</summary>
    private static TextConversationItem Bubble(string text) => new(isUser: false) { Message = $"**{text}**" };

    /// <summary>先堆一屏旧内容，撑出滚动条，好让「底部」这件事有意义</summary>
    private static void FillPreviousContent(ConversationViewModel vm, Window window)
    {
        for (int i = 0; i < 10; i++)
        {
            vm.ItemSink.Add(new TextConversationItem(isUser: false)
            {
                Message = i % 2 == 0 ? $"旧内容 {i}" : string.Join("\n\n", Enumerable.Repeat($"旧段落 {i}", 6)),
            });
        }

        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(); //落位与首屏转档都走正常路径
        Assert.True(window.GetVisualDescendants().OfType<SimpleMarkdownViewer>().Any(), "列表得先有气泡");
    }

    private static Window Show(ConversationViewModel vm)
    {
        // 纯文本档关掉，才谈得上「转档」；测试里显式给，不依赖配置默认值
        vm.IsPlaintext = false;
        Window window = new()
        {
            Width = WindowWidth,
            Height = WindowHeight,
            Content = new ConversationView { DataContext = vm },
        };
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static SimpleMarkdownViewer ViewerOf(Window window, string marker) =>
        window.GetVisualDescendants().OfType<SimpleMarkdownViewer>()
            .Last(v => v.MarkdownText.Contains(marker, StringComparison.Ordinal));
}
