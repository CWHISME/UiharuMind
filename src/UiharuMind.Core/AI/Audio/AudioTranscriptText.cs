using System.Text.RegularExpressions;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 识别文本的清洗：去掉 diarization 模型默认输出自带的说话人/时间戳标签
/// （如 moss-transcribe 的 <c>[0.00][S01]</c>、<c>[1.22]</c>），送去开会话的文本不该带这些记号。
/// </summary>
public static partial class AudioTranscriptText
{
    /// <summary>
    /// 剥掉说话人/时间戳标签并去掉首尾空白。
    /// 只认带小数的时间戳（<c>[0.00]</c>、<c>[1.22]</c>）与 S+数字的说话人标签（<c>[S01]</c>）；
    /// 正文里的方括号引用（如 <c>[1]</c>、<c>[S]</c>）不是标签，原样保留。
    /// </summary>
    /// <param name="text">识别出的原文；null 或空返回空串</param>
    /// <returns>去掉标签并 trim 后的文本</returns>
    public static string StripSpeakerTags(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return SpeakerTag().Replace(text, "").Trim();
    }

    [GeneratedRegex(@"\[\s*(?:\d+\.\d+|[Ss]\d+)\s*\]")]
    private static partial Regex SpeakerTag();
}
