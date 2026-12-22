using System;
using System.Collections.Generic;
using System.Text;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 抢话复盘用的纯文本判定：回声重叠（CJK 二字组 / 拉丁词）、填充附和词表、过短忽略。
/// 照 SpeechUtterancePolicy 与方案 8.2/8.5，无状态、可单测。
/// </summary>
public static class SpeechOverlap
{
    private const string FillerChars = "嗯哦噢啊呃额唔诶哎哈";

    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal)
    {
        "好", "好的", "对", "对的", "是", "是的", "行", "好嘞", "可以",
        "ok", "okay", "um", "uh", "hmm", "mm", "yeah", "yep", "alright"
    };

    /// <summary>归一化：去掉空白与标点、转小写</summary>
    /// <param name="text">原文本</param>
    /// <returns>归一化后的文本（原文本为空时返回空串）</returns>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        StringBuilder builder = new(text.Length);
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) continue;
            builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    /// <summary>按文本类型切词：含 CJK 用二字组（不足两字退回单字），否则按非字母数字切拉丁词</summary>
    /// <param name="text">原文本</param>
    /// <returns>词集合（空文本返回空集合）</returns>
    public static HashSet<string> Tokens(string? text)
    {
        HashSet<string> tokens = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return tokens;
        string trimmed = text.Trim().ToLowerInvariant();

        bool containsCjk = false;
        foreach (char c in trimmed)
        {
            if ((c >= 0x3400 && c <= 0x4DBF) || (c >= 0x4E00 && c <= 0x9FFF))
            {
                containsCjk = true;
                break;
            }
        }
        if (containsCjk)
        {
            string normalized = Normalize(trimmed);
            if (normalized.Length < 2)
            {
                if (normalized.Length == 1) tokens.Add(normalized);
                return tokens;
            }
            for (int i = 0; i < normalized.Length - 1; i++)
                tokens.Add(normalized.Substring(i, 2));
            return tokens;
        }

        // 拉丁：按空白/标点切词（归一化会把空格去掉，所以直接用原文本）
        int start = -1;
        for (int i = 0; i <= trimmed.Length; i++)
        {
            bool isWordChar = i < trimmed.Length && char.IsLetterOrDigit(trimmed[i]);
            if (isWordChar)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                tokens.Add(trimmed.Substring(start, i - start));
                start = -1;
            }
        }
        return tokens;
    }

    /// <summary>两段文本的词集合重叠度 = |交集| / min(|A|, |B|)</summary>
    /// <param name="left">第一段文本</param>
    /// <param name="right">第二段文本</param>
    /// <returns>重叠度 0..1；任一方为空返回 0</returns>
    public static double Overlap(string? left, string? right)
    {
        HashSet<string> a = Tokens(left);
        HashSet<string> b = Tokens(right);
        if (a.Count == 0 || b.Count == 0) return 0;
        int intersection = 0;
        foreach (string token in a)
            if (b.Contains(token)) intersection++;
        return (double)intersection / Math.Min(a.Count, b.Count);
    }

    /// <summary>
    /// 是否只有填充/附和词（"嗯嗯""好的""ok" 等）；空串也算，
    /// 命中则不打断、不提交（方案 8.5）。
    /// </summary>
    /// <param name="text">识别文本</param>
    /// <returns>是填充词返回 true</returns>
    public static bool IsFillerOnly(string? text)
    {
        string normalized = Normalize(text);
        if (normalized.Length == 0) return true;
        if (FillerWords.Contains(normalized)) return true;

        bool allFillerChars = true;
        foreach (char c in normalized)
        {
            if (FillerChars.IndexOf(c) < 0)
            {
                allFillerChars = false;
                break;
            }
        }
        return allFillerChars;
    }

    /// <summary>归一化后不足 2 个字符（咳嗽/碰麦之类），应忽略</summary>
    /// <param name="text">识别文本</param>
    /// <returns>过短返回 true</returns>
    public static bool IsTooShort(string? text) => Normalize(text).Length < 2;
}
