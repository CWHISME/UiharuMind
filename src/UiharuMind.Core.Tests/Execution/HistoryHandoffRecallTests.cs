using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.History;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 记忆压缩末尾的回查段。和委派清单同一条取舍：<b>不由模型写</b>，从历史现算——
/// 原话是约束的第一手来源，"别动 X"这种话正是摘要最容易丢的。
/// 用户本人与派活方（主代理）插话都算，并且有界：条数封顶（<see cref="HistoryHandoff.RecallUserMessages"/>），
/// 逐条原文不截断。这里断言的是「从末尾连续往前带、不跳条」，不钉具体条数。
/// </summary>
public class HistoryHandoffRecallTests
{
    [Fact]
    public void QuotesUserAndDispatcher_NotOtherSources()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "别动 vendor 目录"),
            Annotated("子代理交回的报告", ChatMessageAnnotations.SubAgentReport),
            Annotated("派活方插的话", ChatMessageAnnotations.ParentInterjection),
            Annotated("[小明]: 群里别人的发言", ChatMessageAnnotations.GroupDelivery),
            Annotated("后台任务的构建日志末尾", ChatMessageAnnotations.BackgroundTaskReport),
            Annotated("目标模式的系统注入", ChatMessageAnnotations.GoalModeInjection),
            new(ChatRole.Assistant, "好的"),
            HistoryHandoff.CreateNote("上一份交接文档"), //user 角色,但不是用户说的话
            new(ChatRole.User, "继续"),
        ];

        string recall = HistoryHandoff.BuildRecall(history, null);

        Assert.Contains("- #1: 别动 vendor 目录", recall);
        Assert.Contains("- #3: 派活方插的话", recall); //主代理交代的也算原话,压缩后不能忘
        Assert.Contains("- #9: 继续", recall);
        Assert.DoesNotContain("报告", recall);
        Assert.DoesNotContain("构建日志", recall);
        Assert.DoesNotContain("群里", recall);
        Assert.DoesNotContain("系统注入", recall);
        Assert.DoesNotContain("交接文档", recall); //滚雪球:上一份不能抄进下一份
    }

    /// <summary>子会话里主代理插话是派活方交代的任务，压缩后必须原样留着</summary>
    [Fact]
    public void ParentInterjection_IsKeptVerbatim()
    {
        ChatMessage interjection = new(ChatRole.User, "【主代理】改用本地模型，别动 vendor 目录");
        ChatMessageAnnotations.MarkParentInterjection(interjection);
        List<ChatMessage> history = [interjection, new ChatMessage(ChatRole.User, "收到")];

        List<string> quotes = QuoteLines(HistoryHandoff.BuildRecall(history, null));

        Assert.Equal(2, quotes.Count);
        Assert.Equal("- #1: 【主代理】改用本地模型，别动 vendor 目录", quotes[0]);
    }

    /// <summary>条数封顶：只带最近 30 条，不按篇幅截</summary>
    [Fact]
    public void ShortMessages_AreCappedAtThirty()
    {
        List<ChatMessage> history = Enumerable.Range(1, 40)
            .Select(i => new ChatMessage(ChatRole.User, $"第{i}条"))
            .ToList();

        List<string> quotes = QuoteLines(HistoryHandoff.BuildRecall(history, null));

        int kept = HistoryHandoff.RecallUserMessages; //条数是可调口径，期望从代码里推，别钉死数字
        Assert.Equal(kept, quotes.Count);
        Assert.StartsWith($"- #{41 - kept}:", quotes[0]); //连续地往前带,不跳条
        Assert.StartsWith("- #40:", quotes[^1]); //最新的在最后
    }

    [Fact]
    public void LongMessages_AreKeptVerbatim_AndCappedAtThirty()
    {
        List<ChatMessage> history = Enumerable.Range(1, 40)
            .Select(i => new ChatMessage(ChatRole.User, $"第{i}条" + new string('字', 1000)))
            .ToList();

        List<string> quotes = QuoteLines(HistoryHandoff.BuildRecall(history, null));

        int kept = HistoryHandoff.RecallUserMessages;
        Assert.Equal(kept, quotes.Count);
        Assert.All(quotes, line => Assert.Contains(new string('字', 1000), line)); //原文不截断
        Assert.StartsWith($"- #{41 - kept}:", quotes[0]);
        Assert.StartsWith("- #40:", quotes[^1]);
    }

    /// <summary>只数条数、不比长度：即使只有两条也全带，超长粘贴原样进回忆段</summary>
    [Fact]
    public void MessageCount_IsTheOnlyBound_NotLength()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, new string('旧', 300)),
            new(ChatRole.User, new string('新', 300)),
        ];

        string recall = HistoryHandoff.BuildRecall(history, null);

        Assert.Contains("- #1:", recall);
        Assert.Contains("- #2:", recall);
    }

    [Fact]
    public void PointsToTheTranscript_OnlyWhenOneWasWritten()
    {
        List<ChatMessage> history = Enumerable.Range(1, 45)
            .Select(i => new ChatMessage(ChatRole.User, $"第{i}条"))
            .ToList();

        string withTranscript = HistoryHandoff.BuildRecall(history, "/data/s.transcript.md");
        string without = HistoryHandoff.BuildRecall(history, null);

        int omitted = 45 - QuoteLines(withTranscript).Count;
        Assert.Contains("\"/data/s.transcript.md\"", withTranscript);
        Assert.Contains($"更早的 {omitted} 条消息", withTranscript); //带不下的那些指向转录
        Assert.Contains("`Grep`", withTranscript);
        Assert.DoesNotContain("Grep", without); //搜不了的会话不给一个搜不了的提示
    }

    [Fact]
    public void NothingToRecall_ProducesNothing()
    {
        Assert.Equal(string.Empty, HistoryHandoff.BuildRecall([new ChatMessage(ChatRole.Assistant, "hi")], null));
    }

    private static List<string> QuoteLines(string recall) =>
        recall.Split('\n').Where(line => line.StartsWith("- #", StringComparison.Ordinal)).ToList();

    private static ChatMessage Annotated(string text, string annotation) =>
        new(ChatRole.User, text)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [annotation] = "x" },
        };
}
