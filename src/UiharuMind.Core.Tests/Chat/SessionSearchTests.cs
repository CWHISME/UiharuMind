using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Search;
using UiharuMind.Core.AI.Execution.History;

namespace UiharuMind.Core.Tests.Chat;

/// <summary>
/// 会话内搜索的口径：搜消息历史、与界面显示一致（注入的不搜、点名调用搜敲的那一行），
/// 默认只搜正文——思考与工具结果要用户自己勾上
/// </summary>
public class SessionSearchTests
{
    /// <summary>
    /// 结构化思考 + 工具调用边界之后，正文里的 &lt;think&gt; 仍是引用：
    /// 搜索分类必须与界面卡片同口径，不能把引用词翻进 Thinking。
    /// </summary>
    [Fact]
    public void StructuredReasoning_TagLiteralInBodyStaysTextAcrossBoundary()
    {
        ChatMessage message = new(ChatRole.Assistant,
        [
            new TextReasoningContent("先想"),
            new FunctionCallContent("call-1", "Read"),
            new TextContent("<think>标签内部词</think>答案"),
        ]);

        SessionSearchHit hit = Assert.Single(SessionSearch.Find([message], "标签内部词",
            new SessionSearchOptions(IncludeThinking: true), TestContext.Current.CancellationToken));

        Assert.Equal(ESearchHitKind.Text, hit.Kind);
    }

    [Fact]
    public void Find_MatchesTextIgnoringCase_InHistoryOrder()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "帮我看看 Avalonia 的布局"),
            new(ChatRole.Assistant, "好的"),
            new(ChatRole.Assistant, "avalonia 用的是两遍布局"),
        ];

        List<SessionSearchHit> hits = SessionSearch.Find(history, "AVALONIA", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([0, 2], hits.Select(x => x.MessageIndex));
        Assert.All(hits, x => Assert.Equal(ESearchHitKind.Text, x.Kind));
        Assert.Same(history[2], hits[1].Message);
    }

    /// <summary>审批回应界面上不画，搜索也不该搜到（两边曾各写一份口径而分叉）</summary>
    [Fact]
    public void Find_SkipsApprovalResponses()
    {
        Assert.Empty(SessionSearch.Find([ChatMessageDisplayTests.ApprovalResponse("同意写入")], "同意", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Find_BlankQuery_ReturnsNothing()
    {
        Assert.Empty(SessionSearch.Find([new ChatMessage(ChatRole.User, "随便")], "  ", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Find_ThinkingIsOptIn()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new TextReasoningContent("先排查缓存"), new TextContent("结论在这")]),
            new(ChatRole.Assistant, "<think>缓存命中率</think>正文"),
        ];

        Assert.Empty(SessionSearch.Find(history, "缓存", cancellationToken: TestContext.Current.CancellationToken));

        List<SessionSearchHit> hits = SessionSearch.Find(history, "缓存", new SessionSearchOptions(IncludeThinking: true), TestContext.Current.CancellationToken);
        Assert.Equal([0, 1], hits.Select(x => x.MessageIndex));
        Assert.All(hits, x => Assert.Equal(ESearchHitKind.Thinking, x.Kind));
    }

    [Fact]
    public void Find_BodyWinsOverThinkingInTheSameMessage()
    {
        List<ChatMessage> history =
            [new(ChatRole.Assistant, [new TextReasoningContent("缓存"), new TextContent("缓存已修")])];

        SessionSearchHit hit = Assert.Single(SessionSearch.Find(history, "缓存", new SessionSearchOptions(true, true), TestContext.Current.CancellationToken));

        Assert.Equal(ESearchHitKind.Text, hit.Kind);
    }

    [Fact]
    public void Find_ToolsAreOptIn()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Grep", new Dictionary<string, object?> { ["pattern"] = "LastCached" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "TurnUsageLedger.cs: LastCachedInput")]),
        ];

        Assert.Empty(SessionSearch.Find(history, "LastCached", cancellationToken: TestContext.Current.CancellationToken));

        List<SessionSearchHit> hits = SessionSearch.Find(history, "LastCached", new SessionSearchOptions(IncludeTools: true), TestContext.Current.CancellationToken);
        Assert.Equal([0, 1], hits.Select(x => x.MessageIndex));
        Assert.All(hits, x => Assert.Equal(ESearchHitKind.Tool, x.Kind));
    }

    [Fact]
    public void Find_KnowledgeSnippetsCountAsTools()
    {
        ChatMessage knowledge = new(ChatRole.Tool, "检索到的片段：缓存");
        knowledge.AdditionalProperties = new() { [ChatMessageAnnotations.Knowledge] = true };

        Assert.Empty(SessionSearch.Find([knowledge], "缓存", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(SessionSearch.Find([knowledge], "缓存", new SessionSearchOptions(IncludeTools: true), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Find_OnlyUser_MatchesOnlyUserMessages()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "我问过缓存"),
            new(ChatRole.Assistant, "缓存稍后答复"),
            new(ChatRole.User, "缓存再确认一下"),
            new(ChatRole.System, "缓存交接说明"),
        ];

        List<SessionSearchHit> hits = SessionSearch.Find(history, "缓存", new SessionSearchOptions(OnlyUser: true), TestContext.Current.CancellationToken);

        Assert.Equal([0, 2], hits.Select(x => x.MessageIndex));
        Assert.All(hits, x => Assert.Equal(ESearchHitKind.Text, x.Kind));
    }

    [Fact]
    public void Find_OnlyUser_WithEmptyQuery_ListsAllUserMessages()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "第一条"),
            new(ChatRole.Assistant, "回复"),
            new(ChatRole.User, "第二条"),
        ];

        List<SessionSearchHit> hits = SessionSearch.Find(history, null, new SessionSearchOptions(OnlyUser: true), TestContext.Current.CancellationToken);

        Assert.Equal([0, 2], hits.Select(x => x.MessageIndex));
        Assert.All(hits, x => Assert.StartsWith("第", x.Snippet)); //摘要取正文开头,不记得关键词也能认
    }

    [Fact]
    public void Find_EmptyQuery_WithoutOnlyUser_StillReturnsNothing()
    {
        Assert.Empty(SessionSearch.Find([new ChatMessage(ChatRole.User, "缓存")], null, cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>交接文档、交回报告、子代理来信都是 user 角色，但「只看用户」是翻自己发过的话</summary>
    [Fact]
    public void Find_OnlyUser_SkipsUserRoleMessagesThatAreNotUsersWords()
    {
        ChatMessage report = new(ChatRole.User, "缓存：子代理交回的报告")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageAnnotations.SubAgentReport] = "sub-1" },
        };
        ChatMessage letter = new(ChatRole.User, "缓存：子代理中途来信");
        ChatMessageAnnotations.MarkSubAgentMessage(letter, "sub-1");
        List<ChatMessage> history = [
            HistoryHandoff.CreateNote("缓存：上一份交接文档"),
            report,
            letter,
            new(ChatRole.User, "我问过缓存"),
        ];

        SessionSearchOptions options = new(OnlyUser: true);
        Assert.Equal([3], SessionSearch.Find(history, "缓存", options, TestContext.Current.CancellationToken)
            .Select(x => x.MessageIndex));
        Assert.Equal([3], SessionSearch.Find(history, null, options, TestContext.Current.CancellationToken)
            .Select(x => x.MessageIndex));
    }

    [Fact]
    public void Find_OnlyUser_SkipsInjectedUserMessages()
    {
        ChatMessage injected = new ChatMessage(ChatRole.User, "todo 快照：缓存")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "todo");
        ChatMessage echoed = new ChatMessage(ChatRole.User, "我问过缓存")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history");

        List<SessionSearchHit> hits = SessionSearch.Find([injected, echoed], null, new SessionSearchOptions(OnlyUser: true), TestContext.Current.CancellationToken);

        Assert.Same(echoed, Assert.Single(hits).Message); //与界面同口径:注入的不装成用户消息
    }

    [Fact]
    public void Find_SkipsInjectedButKeepsHistoryEcho()
    {
        ChatMessage injected = new ChatMessage(ChatRole.User, "todo 快照：缓存")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "todo");
        ChatMessage echoed = new ChatMessage(ChatRole.User, "我问过缓存")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history");

        SessionSearchHit hit = Assert.Single(SessionSearch.Find([injected, echoed], "缓存", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Same(echoed, hit.Message);
    }

    [Fact]
    public void Find_NamedSkillSearchesWhatTheUserTyped()
    {
        // 落盘的是技能正文,气泡显示的是用户敲的那一行——搜的得是看得见的那个
        ChatMessage message = new(ChatRole.User, "技能正文：一大段说明");
        message.AdditionalProperties = new()
        {
            [ChatMessageAnnotations.NamedSkill] = "review",
            [ChatMessageAnnotations.NamedSkillInput] = "/review 缓存那块",
        };

        Assert.Single(SessionSearch.Find([message], "缓存", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(SessionSearch.Find([message], "一大段说明", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Find_HandoffNoteSearchesItsBody()
    {
        ChatMessage note = HistoryHandoff.CreateNote("之前在修缓存统计");

        Assert.Single(SessionSearch.Find([note], "缓存统计", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SnippetOf_CollapsesWhitespaceAndMarksCuts()
    {
        string text = new string('甲', 40) + "\n\n命中  词\n" + new string('乙', 100);

        string snippet = SessionSearch.SnippetOf(text, 42, 2);

        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.Contains("命中 词", snippet);
        Assert.DoesNotContain("\n", snippet);
    }
}
