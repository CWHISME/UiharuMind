using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>轻量语义判停策略：文本三态、强续说信号、语义结果三态与阈值边界、等待上限</summary>
public class TurnEndingPolicyTests
{
    // ---- 立即提交：问句 / 陈述 ----

    [Theory]
    [InlineData("你好，今天天气怎么样？")]
    [InlineData("今天天气怎么样。")]
    [InlineData("这个怎么用")]
    public void Decide_ClosedQuestion_SubmitsImmediately(string text)
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text);

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.True(decision.IsSubmitNow);
        Assert.Equal(0, decision.WaitMs);
        Assert.Equal(ETurnEndReason.Closed, decision.Reason);
    }

    [Theory]
    [InlineData("你可以用IPN。")]
    [InlineData("把灯关了。")]
    [InlineData("帮我查一下明天的天气。")]
    [InlineData("今天天气不错。")]
    public void Decide_StatementOrImperativeWithTerminalPunct_SubmitsImmediately(string text)
    {
        // 旧逻辑里这些陈述/祈使句都要进 3000ms join 窗口（真实日志 commit_wait_ms=3800）；现在额外等待为 0
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text);

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(0, decision.WaitMs);
        Assert.Equal(ETurnEndReason.Statement, decision.Reason);
    }

    // ---- 无标点短句：短确认窗，而不是 3s ----

    [Theory]
    [InlineData("帮我查下天气")]
    [InlineData("打开空调")]
    public void Decide_ShortIncompleteWithoutStrongCue_WaitsShortConfirmWindow(string text)
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text);

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.Incomplete, decision.Reason);
        Assert.InRange(decision.WaitMs, 600, 800);
        Assert.Equal(TurnEndingOptions.Default.ShortConfirmMs, decision.WaitMs);
        Assert.True(decision.WaitMs < 3000);
    }

    // ---- 强续说信号：等得比短确认窗长 ----

    [Theory]
    [InlineData("我觉得还行，但是")]
    [InlineData("因为")]
    [InlineData("然后")]
    [InlineData("所以")]
    [InlineData("我想问一下")]
    [InlineData("就比如说这样")]
    [InlineData("第一、")]
    [InlineData("第一点")]
    public void Decide_StrongContinuationCue_WaitsLongerThanShortWindow(string text)
    {
        TurnEndingOptions options = TurnEndingOptions.Default;
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text);

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.ContinuationCue, decision.Reason);
        Assert.Equal(options.StrongContinuationWaitMs, decision.WaitMs);
        Assert.True(decision.WaitMs > options.ShortConfirmMs);
    }

    // ---- 语义模型：判完成 ----

    [Fact]
    public void Decide_SemanticCompleteOnUnpunctuatedShortSentence_SubmitsImmediately()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(true, 0.92));

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticComplete, decision.Reason);
        Assert.False(decision.SemanticUnavailable);
    }

    [Fact]
    public void Decide_SemanticCompleteOnStrongCueWithHighConfidence_StillSubmits()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("因为", new SemanticTurnResult(true, 0.9));

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticComplete, decision.Reason);
    }

    [Fact]
    public void Decide_SemanticCompleteWithLowConfidenceOnStrongCue_StillWaits()
    {
        // 判定 true 但概率低于阈值：PreferVerdict 下按完成走但记为低置信；明显半句尾时仍等
        TurnEndingDecision decision = TurnEndingPolicy.Decide("因为", new SemanticTurnResult(true, 0.4));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticLowConfidence, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.StrongContinuationWaitMs, decision.WaitMs);
    }

    [Fact]
    public void Decide_SemanticCompleteWithLowConfidenceWithoutStrongCue_Submits()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(true, 0.4));

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticComplete, decision.Reason);
    }

    // ---- 语义模型：判未完成 ----

    [Fact]
    public void Decide_SemanticIncomplete_WaitsSemanticWindow()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(false, 0.15));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.SemanticIncompleteWaitMs, decision.WaitMs);
        Assert.True(decision.WaitMs <= 1500);
    }

    [Fact]
    public void Decide_SemanticIncompleteWithStrongCue_UsesStrongWindow()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("我觉得还行，但是", new SemanticTurnResult(false, 0.1));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.StrongContinuationWaitMs, decision.WaitMs);
    }

    [Fact]
    public void Decide_ClosedQuestionWithConfidentSemanticIncomplete_WaitsOnlyBoundedDisputeWindow()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("你好，今天天气怎么样？", new SemanticTurnResult(false, 0.05));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.TerminalDisputeWaitMs, decision.WaitMs);
        Assert.True(decision.WaitMs < TurnEndingOptions.Default.SemanticIncompleteWaitMs);
    }

    [Fact]
    public void Decide_StatementWithConfidentSemanticIncomplete_WaitsOnlyBoundedDisputeWindow()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("把灯关了。", new SemanticTurnResult(false, 0.1));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.TerminalDisputeWaitMs, decision.WaitMs);
    }

    [Fact]
    public void Decide_ClosedQuestionWithWeakConflictingIncomplete_TrustsText()
    {
        // Complete=false 但概率 0.8 过阈值：PreferVerdict 下算低置信的「未完成」，闭合问句直接提交
        TurnEndingDecision decision = TurnEndingPolicy.Decide("你好，今天天气怎么样？", new SemanticTurnResult(false, 0.8));

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.Closed, decision.Reason);
    }

    [Fact]
    public void Decide_ClosedQuestionWithSemanticComplete_SubmitsWithClosedReason()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("今天天气怎么样？", new SemanticTurnResult(true, 0.95));

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.Closed, decision.Reason);
        Assert.False(decision.SemanticUnavailable);
    }

    // ---- 语义模型：Unknown / 不可用 ----

    [Fact]
    public void Decide_SemanticUnknown_FallsBackToTextRules()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", SemanticTurnResult.Unknown);

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.Incomplete, decision.Reason);
        Assert.Equal(TurnEndingOptions.Default.ShortConfirmMs, decision.WaitMs);
        Assert.True(decision.SemanticUnavailable);
    }

    [Fact]
    public void Decide_SemanticNull_FallsBackToTextRules()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("因为", null);

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.ContinuationCue, decision.Reason);
        Assert.True(decision.SemanticUnavailable);
    }

    [Fact]
    public void Decide_SemanticWithoutVerdict_TreatedAsUnknown()
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(null, 0.9));

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.Incomplete, decision.Reason);
        Assert.True(decision.SemanticUnavailable);
    }

    // ---- 阈值边界与冲突口径 ----

    [Fact]
    public void Decide_SemanticProbabilityAtThreshold_CountsAsComplete()
    {
        TurnEndingOptions options = new() { ConflictPolicy = ESemanticConflictPolicy.PreferProbability };
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气",
            new SemanticTurnResult(false, options.SemanticThreshold), options);

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticComplete, decision.Reason);
    }

    [Fact]
    public void Decide_SemanticProbabilityJustBelowThreshold_CountsAsIncomplete()
    {
        TurnEndingOptions options = new() { ConflictPolicy = ESemanticConflictPolicy.PreferProbability };
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气",
            new SemanticTurnResult(true, options.SemanticThreshold - 0.001), options);

        Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, decision.Reason);
        Assert.Equal(options.SemanticIncompleteWaitMs, decision.WaitMs);
    }

    [Fact]
    public void Decide_SemanticWithoutProbability_TrustsVerdictOnly()
    {
        TurnEndingDecision complete = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(true, -1));
        TurnEndingDecision incomplete = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(false, -1));

        Assert.Equal(ETurnEndAction.SubmitNow, complete.Action);
        Assert.Equal(ETurnEndReason.SemanticComplete, complete.Reason);
        Assert.Equal(ETurnEndAction.WaitContinuation, incomplete.Action);
        Assert.Equal(ETurnEndReason.SemanticIncomplete, incomplete.Reason);
    }

    [Theory]
    [InlineData(ESemanticConflictPolicy.PreferVerdict, ETurnEndAction.WaitContinuation, ETurnEndReason.SemanticIncomplete)]
    [InlineData(ESemanticConflictPolicy.PreferProbability, ETurnEndAction.SubmitNow, ETurnEndReason.SemanticComplete)]
    [InlineData(ESemanticConflictPolicy.FallBackToText, ETurnEndAction.WaitContinuation, ETurnEndReason.Incomplete)]
    public void Decide_SemanticConflict_ResolvesByConfiguredPolicy(ESemanticConflictPolicy policy,
        ETurnEndAction expectedAction, ETurnEndReason expectedReason)
    {
        TurnEndingOptions options = new() { ConflictPolicy = policy };
        // 判定说未完成、概率 0.85 说完成：分别走 信判定 / 信概率 / 回退纯文本规则
        TurnEndingDecision decision = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(false, 0.85), options);

        Assert.Equal(expectedAction, decision.Action);
        Assert.Equal(expectedReason, decision.Reason);
        Assert.Equal(policy == ESemanticConflictPolicy.FallBackToText, decision.SemanticUnavailable);
    }

    // ---- 超短文本兜底 ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("嗯。")]
    public void Decide_EmptyOrTooShortText_SubmitsImmediatelyWithoutWaiting(string text)
    {
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text);

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.TooShort, decision.Reason);
        Assert.Equal(0, decision.WaitMs);
    }

    // ---- 等待上限 ----

    [Fact]
    public void Decide_DefaultOptions_WaitsStayWithinBounds()
    {
        TurnEndingOptions options = TurnEndingOptions.Default;
        string[] incompleteTexts = ["帮我查下天气", "因为", "我觉得还行，但是", "然后", "第一、"];

        Assert.InRange(options.ShortConfirmMs, 600, 800);
        Assert.True(options.StrongContinuationWaitMs > options.ShortConfirmMs);
        Assert.True(options.SemanticIncompleteWaitMs <= 1500);
        foreach (string text in incompleteTexts)
        {
            Assert.InRange(TurnEndingPolicy.Decide(text).WaitMs, 0, options.MaxWaitMs);
            Assert.InRange(TurnEndingPolicy.Decide(text, new SemanticTurnResult(false, 0.1)).WaitMs, 0, options.MaxWaitMs);
        }
    }

    [Fact]
    public void Decide_ConfiguredWaitsOverMax_AreClampedToMaxWaitMs()
    {
        TurnEndingOptions options = new()
        {
            ShortConfirmMs = 5000,
            StrongContinuationWaitMs = 9000,
            SemanticIncompleteWaitMs = 7000,
            TerminalDisputeWaitMs = 6000,
            MaxWaitMs = 2000
        };

        TurnEndingDecision[] decisions =
        [
            TurnEndingPolicy.Decide("帮我查下天气", null, options),
            TurnEndingPolicy.Decide("因为", null, options),
            TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(false, 0.1), options),
            TurnEndingPolicy.Decide("把灯关了。", new SemanticTurnResult(false, 0.1), options)
        ];

        foreach (TurnEndingDecision decision in decisions)
        {
            Assert.Equal(ETurnEndAction.WaitContinuation, decision.Action);
            Assert.Equal(options.MaxWaitMs, decision.WaitMs);
        }
    }

    [Fact]
    public void Decide_MaxWaitZero_SubmitsImmediately_DisablesWaiting()
    {
        TurnEndingOptions options = new() { MaxWaitMs = 0 };

        TurnEndingDecision cue = TurnEndingPolicy.Decide("我觉得还行，但是", null, options);
        TurnEndingDecision semantic = TurnEndingPolicy.Decide("帮我查下天气", new SemanticTurnResult(false, 0.1), options);
        TurnEndingDecision question = TurnEndingPolicy.Decide("你好，今天天气怎么样？",
            new SemanticTurnResult(false, 0.05), options);

        Assert.Equal(ETurnEndAction.SubmitNow, cue.Action);
        Assert.Equal(ETurnEndReason.ContinuationCue, cue.Reason);
        Assert.Equal(ETurnEndAction.SubmitNow, semantic.Action);
        Assert.Equal(ETurnEndAction.SubmitNow, question.Action);
        Assert.Equal(ETurnEndReason.Closed, question.Reason);
    }

    [Fact]
    public void Decide_TerminalDisputeZero_TrustsTextOverSemantic()
    {
        TurnEndingOptions options = new() { TerminalDisputeWaitMs = 0 };
        TurnEndingDecision decision = TurnEndingPolicy.Decide("你好，今天天气怎么样？",
            new SemanticTurnResult(false, 0.05), options);

        Assert.Equal(ETurnEndAction.SubmitNow, decision.Action);
        Assert.Equal(ETurnEndReason.Closed, decision.Reason);
    }

    // ---- UtteranceText.HasStrongContinuationCue ----

    [Theory]
    [InlineData("我觉得还行，但是", true)]
    [InlineData("因为", true)]
    [InlineData("然后", true)]
    [InlineData("所以", true)]
    [InlineData("那个", true)]
    [InlineData("我想问一下", true)]
    [InlineData("就比如说这样", true)]
    [InlineData("我觉得第一、", true)]
    [InlineData("第一点", true)]
    [InlineData("这个，还有", true)]
    [InlineData("你可以用IPN。", false)]
    [InlineData("帮我查下天气", false)]
    [InlineData("今天天气不错", false)]
    [InlineData("", false)]
    public void HasStrongContinuationCue_DetectsHalfSentenceCues(string text, bool expected)
    {
        Assert.Equal(expected, UtteranceText.HasStrongContinuationCue(text));
    }
}
