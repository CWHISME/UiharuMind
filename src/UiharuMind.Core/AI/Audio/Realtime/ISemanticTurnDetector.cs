namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 语义判停：话轮静音边界后判断用户这句话是否说完，用来复核/延迟提交过早的话轮
/// </summary>
public interface ISemanticTurnDetector
{
    /// <summary>检测器是否可用（CLI 与模型都在）</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 判断这段音频是否说完；不可用、超时、取消或解析失败返回 <see cref="SemanticTurnResult.Unknown"/>，不抛异常
    /// </summary>
    /// <param name="pcm16Le">16 kHz 单声道 PCM16LE（实现可只取最近 8 秒）</param>
    /// <param name="cancellationToken">取消</param>
    /// <returns>判定结果</returns>
    Task<SemanticTurnResult> DetectAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken);
}

/// <summary>语义判停结果</summary>
/// <param name="Complete">true 说完 / false 没说完 / null 未知（检测失败）</param>
/// <param name="Probability">说完概率 0..1；未知为 -1</param>
public readonly record struct SemanticTurnResult(bool? Complete, double Probability)
{
    /// <summary>检测失败或不可用的结果</summary>
    public static SemanticTurnResult Unknown => new(null, -1);
}
