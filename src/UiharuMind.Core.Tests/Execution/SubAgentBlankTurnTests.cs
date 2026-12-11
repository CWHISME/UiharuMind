using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.Tools;

namespace UiharuMind.Core.Tests.Execution;

public class SubAgentBlankTurnTests
{
    private static readonly DateTimeOffset Epoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BlankTurnStreak_IsAnchoredAtFirstTurnAndExpiresAfterTenMinutes()
    {
        ChatSession session = NewSession(Guid.NewGuid().ToString("N"));
        SubAgentTool.RecordBlankTurn(session.SessionId, Epoch);
        SubAgentTool.RecordBlankTurn(session.SessionId, Epoch.AddMinutes(9));

        Assert.NotNull(SubAgentTool.TryBuildBlankTurnRefusal(session, Epoch.AddMinutes(9)));
        Assert.Null(SubAgentTool.TryBuildBlankTurnRefusal(session, Epoch.AddMinutes(10).AddTicks(1)));
    }

    [Fact]
    public void SuccessfulNonemptyTurn_ClearsBlankTurnStreak()
    {
        ChatSession session = NewSession(Guid.NewGuid().ToString("N"));
        SubAgentTool.RecordBlankTurn(session.SessionId, Epoch);

        SubAgentTool.ReportAccumulator report = new();
        report.Add(new TextContent("已完成"));
        if (!report.ProducedNothing) SubAgentTool.ClearBlankTurn(session.SessionId);
        SubAgentTool.RecordBlankTurn(session.SessionId, Epoch.AddMinutes(1));

        Assert.Null(SubAgentTool.TryBuildBlankTurnRefusal(session, Epoch.AddMinutes(1)));
    }

    [Fact]
    public void ToolCallWithoutText_IsNotProducedNothing()
    {
        SubAgentTool.ReportAccumulator report = new();
        report.Add(new FunctionCallContent("call-1", "Grep", null));

        Assert.False(report.ProducedNothing);
    }

    [Fact]
    public void TextlessTurnWithoutToolCall_IsProducedNothing()
    {
        SubAgentTool.ReportAccumulator report = new();

        Assert.True(report.ProducedNothing);
    }

    /// <summary>
    /// 换路后的报告说明要分得清「写出了结论」和「只剩过程旁白」：
    /// 工具调用会清空结论区，此后没有正文时不能再声称"以他最后的正文为准"。
    /// </summary>
    [Fact]
    public void ToolCallClearsConclusion_ButKeepsAllTextForFallback()
    {
        SubAgentTool.ReportAccumulator report = new();
        report.Add(new TextContent("我接下来去查 flag"));
        report.Add(new FunctionCallContent("call-1", "Grep", null));

        Assert.False(report.HasConclusion);
        Assert.True(report.NeedsSummary); //只有旁白,结论区空——正是要追加总结轮的形状

        report.Add(new TextContent("结论：flag 已设置"));
        Assert.True(report.HasConclusion);
        Assert.False(report.NeedsSummary);
    }

    /// <summary>
    /// 总结轮本身也可能没写出正文：NeedsSummary 依然为真、HasConclusion 依然为假。
    /// 报告说明必须能区分「总结轮补出了结论」与「总结轮也没结论」，否则同一句里会既说
    /// 任务未完成、又说结论已补出。
    /// </summary>
    [Fact]
    public void SummaryRoundWithoutText_StillHasNoConclusion()
    {
        SubAgentTool.ReportAccumulator report = new();
        report.Add(new TextContent("我接下来去查 flag"));
        report.Add(new FunctionCallContent("call-1", "Grep", null));

        // 模拟总结轮只吐了思考、没有正文：NeedsSummary 不变，结论区仍是空的
        report.Add(new Microsoft.Extensions.AI.TextReasoningContent("再想想"));

        Assert.False(report.HasConclusion);
        Assert.True(report.NeedsSummary);
    }

    private static ChatSession NewSession(string id) => new("test", new CharacterData { CharacterId = "test" })
    {
        SessionId = id,
        ParentSessionId = "parent",
    };
}
