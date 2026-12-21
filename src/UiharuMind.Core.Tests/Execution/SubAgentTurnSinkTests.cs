using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Tools;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 子代理落点的<b>活职责</b>：只攒交给主代理的报告（半截正文的补存已不在本类，
/// 由 <c>TurnDriver</c> 的驱动侧缓冲承担）。这些分支在删除旧的
/// <c>TakeStreamingText</c> 测试时一起消失过，专门钉回来。
/// </summary>
public class SubAgentTurnSinkTests
{
    /// <summary>
    /// 一整发重来（断线重试/自愈重发）：失败那一发写进报告的旁白要退回去，
    /// 退回位置是 <see cref="ServiceCallStartedContent"/> 记下的水位，
    /// 而不是更早的轮首——否则重发范围会一直推到第一发的内容之后
    /// </summary>
    [Fact]
    public void StreamRestart_RollsBackTheReportToTheLastCallStart()
    {
        SubAgentTurnSink sink = new();
        sink.Apply(new TextContent("第一发正文"));
        sink.Apply(new FunctionCallContent("c1", "Grep", null)); //第一发正文到此只是旁白,报告从调用后重算
        sink.Apply(ServiceCallStartedContent.Instance); //记水位：重发退回这里
        sink.Apply(new TextContent("重发前多写的旁白"));
        sink.Apply(StreamRestartContent.Instance); //整段重来

        string report = sink.Report.Build(false);
        Assert.Contains("第一发正文", report); //水位之前的正文保住了
        Assert.DoesNotContain("重发前多写的旁白", report); //失败那一发的旁白被回滚
    }

    /// <summary>
    /// 退化换路：复读那一轮写进报告的重复正文必须整段丢掉，只留换路后的结论。
    /// 不清的话主代理会收到「重复垃圾 + 结论」——正是要修的那个症状。
    /// </summary>
    [Fact]
    public void DiscardRunText_DropsDegeneratedText_KeepsRerouteConclusion()
    {
        SubAgentTurnSink sink = new();

        SubAgentTool.ReportAccumulator.ReportMark runStart = sink.MarkRun();
        sink.Apply(new TextContent("复读复读复读"));
        sink.Apply(new TextContent("复读复读复读"));
        Assert.Contains("复读", sink.Report.Build(false)); //退化轮的东西确实进了报告

        sink.DiscardRunText(runStart); //退化：整段丢弃
        sink.Apply(new TextContent("换路后的结论"));

        string report = sink.Report.Build(false);
        Assert.DoesNotContain("复读", report);
        Assert.Contains("换路后的结论", report);
    }

    /// <summary>
    /// 退化丢弃后，整段重发水位要一起退回；否则下一轮紧跟的 StreamRestartContent
    /// 会退到一个指向作废内容的悬空水位，把本不该丢的东西清掉。
    /// </summary>
    [Fact]
    public void DiscardRunText_AlsoResetsStreamRestartWatermark()
    {
        SubAgentTurnSink sink = new();
        sink.Apply(new TextContent("上一轮的有效正文"));

        SubAgentTool.ReportAccumulator.ReportMark runStart = sink.MarkRun();
        sink.Apply(ServiceCallStartedContent.Instance); //把内部水位推到退化轮
        sink.Apply(new TextContent("退化轮的重复正文"));
        sink.DiscardRunText(runStart); //连同内部水位一起退回 runStart

        // 下一轮的重发：应退回 runStart（保留有效正文），而不是退化轮那个作废水位
        sink.Apply(new TextContent("重发写坏的一截"));
        sink.Apply(StreamRestartContent.Instance);

        string report = sink.Report.Build(false);
        Assert.Contains("上一轮的有效正文", report);
        Assert.DoesNotContain("退化轮的重复正文", report);
        Assert.DoesNotContain("重发写坏的一截", report);
    }

    /// <summary>
    /// 插话标记不受正文回滚影响：重复轮里插过的话，换路后仍要在报告里交代来源
    /// </summary>
    [Fact]
    public void DiscardRunText_KeepsInterjectionFlags()
    {
        SubAgentTurnSink sink = new();
        SubAgentTool.ReportAccumulator.ReportMark runStart = sink.MarkRun();

        sink.Apply(new TextContent("复读复读复读"));
        sink.Apply(new UserMessageContent(new ChatMessage(ChatRole.User, "插话"), isInterjection: true));

        sink.DiscardRunText(runStart);

        Assert.True(sink.SawUserInterjection);
    }

    /// <summary>
    /// 插话分两种来源（用户 / 派活方），报告里要分开交代：一个都不能漏、不能串
    /// </summary>
    [Fact]
    public void Interjections_AreFlaggedSeparately()
    {
        SubAgentTurnSink sink = new();
        ChatMessage user = new(ChatRole.User, "用户的插话");
        ChatMessage parent = new(ChatRole.User, "派活方的插话");
        ChatMessageAnnotations.MarkParentInterjection(parent);

        sink.Apply(new UserMessageContent(user, isInterjection: true));
        sink.Apply(new UserMessageContent(parent, isInterjection: true));

        Assert.True(sink.SawUserInterjection);
        Assert.True(sink.SawParentInterjection);
    }

    /// <summary>本轮开头的输入不是插话：两个标记都该保持干净</summary>
    [Fact]
    public void NonInterjection_LeavesTheFlagsClean()
    {
        SubAgentTurnSink sink = new();
        sink.Apply(new UserMessageContent(new ChatMessage(ChatRole.User, "委派内容")));

        Assert.False(sink.SawUserInterjection);
        Assert.False(sink.SawParentInterjection);
    }
}