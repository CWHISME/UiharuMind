using System;

namespace UiharuMind.Core.AI.Audio;

/// <summary>判停动作</summary>
public enum ETurnEndAction
{
    /// <summary>立即提交</summary>
    SubmitNow,

    /// <summary>进入等待窗等续说，到点仍无语音就提交已有文本</summary>
    WaitContinuation
}

/// <summary>判停原因（日志/指标用）</summary>
public enum ETurnEndReason
{
    /// <summary>问句/结构闭合（Closed）：立即提交</summary>
    Closed,

    /// <summary>陈述/祈使：有终止标点无疑问信号（Statement），立即提交</summary>
    Statement,

    /// <summary>无终止标点且无强续说信号：短确认窗后提交</summary>
    Incomplete,

    /// <summary>强续说信号（半句尾/续接词/末尾逗号顿号/列举未完）：长窗等续说</summary>
    ContinuationCue,

    /// <summary>语义模型判完成：立即提交</summary>
    SemanticComplete,

    /// <summary>语义模型判未完成：扩展窗等续说</summary>
    SemanticIncomplete,

    /// <summary>语义模型判完成但置信不足，且文本有明显半句尾：仍按强续说等</summary>
    SemanticLowConfidence,

    /// <summary>超短文本兜底（有效字符 ≤ 1，含空串）：不等，直接交调用方处理</summary>
    TooShort
}

/// <summary>语义结果里判定（Complete）与概率阈值冲突时的取舍口径</summary>
public enum ESemanticConflictPolicy
{
    /// <summary>信模型判定（默认）：Complete 为 true 按完成、为 false 按未完成；低置信的结论交给文本信号兜底</summary>
    PreferVerdict,

    /// <summary>信概率：按说完概率是否达到阈值决定</summary>
    PreferProbability,

    /// <summary>视作 Unknown，退回纯文本规则</summary>
    FallBackToText
}

/// <summary>
/// 语义判停策略参数。前置条件：调用本策略时 VAD 静音边界（默认 400ms）与追加静音（默认 800ms）都已等完，
/// 用户已静了约 1.2s；这里的等待是「额外」的，所以量级是百毫秒到 1.5s，而不是旧的 3000ms 组装窗
/// （旧逻辑叠加后真实 commit_wait_ms 常到 3800ms）。所有等待都不会超过 <see cref="MaxWaitMs"/>。
/// </summary>
public sealed record TurnEndingOptions
{
    /// <summary>默认参数</summary>
    public static TurnEndingOptions Default { get; } = new();

    /// <summary>
    /// 无终止标点、又没有强续说信号的短确认窗（毫秒），取 700（600–800 档）。
    /// 这类短句（「帮我查下天气」「打开空调」）多半已说完、只是识别没带标点；前面已静了 1.2s，
    /// 再给 700ms 足以接住真正想续说的人，又不至于让常见指令白等 3s。
    /// </summary>
    public int ShortConfirmMs { get; init; } = 700;

    /// <summary>
    /// 强续说信号（半句尾「因为/但是」、续接词开头、末尾逗号顿号、列举未完）时的等待（毫秒），取 1600。
    /// 用户明显话没说完，给得比短确认窗长；但前面已有 1.2s 静音，1.6s 已覆盖正常停顿回接，再长就是干等。
    /// </summary>
    public int StrongContinuationWaitMs { get; init; } = 1600;

    /// <summary>
    /// 语义模型判未完成、文本又没有强信号时的扩展等待（毫秒），取 1500。
    /// 按需求控制在 ~1.5s 内，不再回到旧的 3000ms。
    /// </summary>
    public int SemanticIncompleteWaitMs { get; init; } = 1500;

    /// <summary>
    /// 文本已闭合（问句/带终止标点的陈述）而语义模型有把握地判未完成时，最多只等的回接窗（毫秒），取 400。
    /// 取舍：文本闭合时以文本为主，问句被模型误判也只多等 0.4s，而不是拖满 1.5s；0 表示完全以文本为准。
    /// </summary>
    public int TerminalDisputeWaitMs { get; init; } = 400;

    /// <summary>
    /// 策略侧等待硬上限（毫秒），取 2000；任何等待都不超过它。0 表示关闭等待（全部立即提交，
    /// 对应 UtteranceJoinGapMs=0 关闭组装的语义）。最终硬上限仍由会话的 VadMaxSpeechMs 兜底。
    /// </summary>
    public int MaxWaitMs { get; init; } = 2000;

    /// <summary>
    /// 语义说完概率阈值：P(complete) ≥ 该值视为完成，取 0.6。
    /// 略偏「完成」：前置静音已有 1.2s，过早提交（截断用户话）的代价高于多等几百毫秒；不用 0.5 是为了避免模型瞎猜时提前切断。
    /// </summary>
    public double SemanticThreshold { get; init; } = 0.6;

    /// <summary>语义判定与概率阈值冲突时的口径，默认信模型判定</summary>
    public ESemanticConflictPolicy ConflictPolicy { get; init; } = ESemanticConflictPolicy.PreferVerdict;
}

/// <summary>判停决策：立即提交，或带等待毫秒与原因进入续说等待</summary>
public readonly record struct TurnEndingDecision
{
    private TurnEndingDecision(ETurnEndAction action, int waitMs, ETurnEndReason reason, bool semanticUnavailable)
    {
        Action = action;
        WaitMs = waitMs;
        Reason = reason;
        SemanticUnavailable = semanticUnavailable;
    }

    /// <summary>判停动作</summary>
    public ETurnEndAction Action { get; }

    /// <summary>续说等待毫秒；<see cref="ETurnEndAction.SubmitNow"/> 时为 0</summary>
    public int WaitMs { get; }

    /// <summary>判定原因</summary>
    public ETurnEndReason Reason { get; }

    /// <summary>语义结果不可用（未启用/超时/失败/冲突回落），本次按纯文本规则判定</summary>
    public bool SemanticUnavailable { get; }

    /// <summary>是否立即提交</summary>
    public bool IsSubmitNow => Action == ETurnEndAction.SubmitNow;

    /// <summary>立即提交</summary>
    /// <param name="reason">判定原因</param>
    /// <param name="semanticUnavailable">语义结果是否不可用</param>
    /// <returns>判停决策</returns>
    public static TurnEndingDecision SubmitNow(ETurnEndReason reason, bool semanticUnavailable = false) =>
        new(ETurnEndAction.SubmitNow, 0, reason, semanticUnavailable);

    /// <summary>进入续说等待</summary>
    /// <param name="waitMs">等待毫秒（策略已按 MaxWaitMs 夹紧）</param>
    /// <param name="reason">判定原因</param>
    /// <param name="semanticUnavailable">语义结果是否不可用</param>
    /// <returns>判停决策</returns>
    public static TurnEndingDecision WaitContinuation(int waitMs, ETurnEndReason reason, bool semanticUnavailable = false) =>
        new(ETurnEndAction.WaitContinuation, Math.Max(0, waitMs), reason, semanticUnavailable);
}

/// <summary>
/// 轻量语义判停策略：VAD 静音边界 + 追加静音走完后，决定「立即提交」还是「再等一小段续说」。
/// 纯文本三态 + 强续说信号 + 可选语义模型结果按固定优先级合成，纯函数、无 IO、无状态。
/// 空文本与噪声/附和（<see cref="UtteranceText.IsNoiseOrAck"/>）由调用方先行处理，这里只判非空正文。
/// </summary>
public static class TurnEndingPolicy
{
    /// <summary>
    /// 给出判停决策。优先级：文本闭合（Closed/Statement）→ 超短兜底 → 语义结果 → 强续说信号 → 短确认窗。
    /// </summary>
    /// <param name="text">识别文本</param>
    /// <param name="semantic">语义模型结果；null 或 Unknown 时退回纯文本规则</param>
    /// <param name="options">策略参数；null 用默认值</param>
    /// <returns>判停决策：立即提交，或带等待毫秒与原因的续说等待</returns>
    public static TurnEndingDecision Decide(string? text, SemanticTurnResult? semantic = null, TurnEndingOptions? options = null)
    {
        TurnEndingOptions opt = options ?? TurnEndingOptions.Default;
        int maxWaitMs = Math.Max(0, opt.MaxWaitMs);
        ESemanticVerdict verdict = ResolveSemantic(semantic, opt, out bool weakSemantic);
        bool semanticUnavailable = verdict == ESemanticVerdict.Unknown;

        string trimmed = (text ?? "").Trim();
        EUtteranceClosure closure = UtteranceText.Classify(trimmed);

        // 问句/带终止标点的陈述：文本已闭合，直接提交。
        // 语义模型只有「有把握地判未完成」时才给一个有上限的短回接窗，避免问句/陈述被无谓拖满扩展窗。
        if (closure == EUtteranceClosure.Closed || closure == EUtteranceClosure.Statement)
        {
            if (verdict == ESemanticVerdict.Incomplete && !weakSemantic && opt.TerminalDisputeWaitMs > 0 && maxWaitMs > 0)
                return TurnEndingDecision.WaitContinuation(Math.Min(opt.TerminalDisputeWaitMs, maxWaitMs),
                    ETurnEndReason.SemanticIncomplete, semanticUnavailable);
            ETurnEndReason reason = closure == EUtteranceClosure.Closed ? ETurnEndReason.Closed : ETurnEndReason.Statement;
            return TurnEndingDecision.SubmitNow(reason, semanticUnavailable);
        }

        // 超短兜底：有效字符 ≤ 1（空串、残字）不值得等，交给调用方的空文本/噪声分支处理
        if (UtteranceText.SignificantLength(trimmed) <= 1)
            return TurnEndingDecision.SubmitNow(ETurnEndReason.TooShort, semanticUnavailable);

        bool strongCue = UtteranceText.HasStrongContinuationCue(trimmed);
        switch (verdict)
        {
            case ESemanticVerdict.Complete:
                // 模型判完成但置信不足，且文本有明显半句尾（「因为」）→ 仍按强续说等
                if (weakSemantic && strongCue)
                    return WaitOrSubmit(opt.StrongContinuationWaitMs, ETurnEndReason.SemanticLowConfidence, maxWaitMs, semanticUnavailable);
                return TurnEndingDecision.SubmitNow(ETurnEndReason.SemanticComplete, semanticUnavailable);

            case ESemanticVerdict.Incomplete:
                return WaitOrSubmit(strongCue ? opt.StrongContinuationWaitMs : opt.SemanticIncompleteWaitMs,
                    ETurnEndReason.SemanticIncomplete, maxWaitMs, semanticUnavailable);

            default:
                // 语义不可用/未知：退回纯文本规则；强续说信号等长一点，其余只给短确认窗
                if (strongCue)
                    return WaitOrSubmit(opt.StrongContinuationWaitMs, ETurnEndReason.ContinuationCue, maxWaitMs, semanticUnavailable);
                return WaitOrSubmit(opt.ShortConfirmMs, ETurnEndReason.Incomplete, maxWaitMs, semanticUnavailable);
        }
    }

    private enum ESemanticVerdict
    {
        Unknown,
        Complete,
        Incomplete
    }

    // 策略侧硬上限：任何等待都不超过 MaxWaitMs；被压到 0 等价于立即提交（MaxWaitMs=0 即关闭等待）
    private static TurnEndingDecision WaitOrSubmit(int waitMs, ETurnEndReason reason, int maxWaitMs, bool semanticUnavailable)
    {
        int clamped = Math.Min(waitMs, maxWaitMs);
        return clamped <= 0
            ? TurnEndingDecision.SubmitNow(reason, semanticUnavailable)
            : TurnEndingDecision.WaitContinuation(clamped, reason, semanticUnavailable);
    }

    // 把语义结果收成三态；weak 表示模型结论与概率相悖（PreferVerdict 下按结论走，但标记置信不足，交给文本信号兜底）
    private static ESemanticVerdict ResolveSemantic(SemanticTurnResult? result, TurnEndingOptions options, out bool weak)
    {
        weak = false;
        if (result is null) return ESemanticVerdict.Unknown;
        SemanticTurnResult semantic = result.Value;
        if (semantic.Complete is not bool verdict) return ESemanticVerdict.Unknown;

        // 没有概率：只信判定
        if (semantic.Probability < 0)
            return verdict ? ESemanticVerdict.Complete : ESemanticVerdict.Incomplete;

        bool byProbability = semantic.Probability >= options.SemanticThreshold;
        if (byProbability == verdict)
            return verdict ? ESemanticVerdict.Complete : ESemanticVerdict.Incomplete;

        // 判定与概率冲突：按配置口径取舍（FallBackToText 视作 Unknown，退回纯文本规则）
        switch (options.ConflictPolicy)
        {
            case ESemanticConflictPolicy.PreferProbability:
                return byProbability ? ESemanticVerdict.Complete : ESemanticVerdict.Incomplete;
            case ESemanticConflictPolicy.PreferVerdict:
                weak = true;
                return verdict ? ESemanticVerdict.Complete : ESemanticVerdict.Incomplete;
            default:
                return ESemanticVerdict.Unknown;
        }
    }
}
