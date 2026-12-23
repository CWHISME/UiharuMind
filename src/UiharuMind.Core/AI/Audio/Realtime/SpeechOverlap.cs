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
    private const int MinFuzzyTokens = 3; // 容错重叠度至少这么多个词才有意义（太短容易被偶发尾字命中误判）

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
    /// 容错重叠度：ASR 把回声转写错一两个字时用。CJK 二字组允许错首字（末字对上即算命中），
    /// 拉丁仍按词集合精确比对；分母同 <see cref="Overlap"/>。听方词数不足 <c>MinFuzzyTokens</c>
    /// （归一化后太短）时返回 0，避免短句靠偶发尾字误判。
    /// </summary>
    /// <param name="left">第一段文本（heard）</param>
    /// <param name="right">第二段文本（参考）</param>
    /// <returns>容错重叠度 0..1；任一方为空返回 0</returns>
    public static double FuzzyOverlap(string? left, string? right)
    {
        HashSet<string> heard = Tokens(left);
        HashSet<string> reference = Tokens(right);
        if (heard.Count == 0 || reference.Count == 0) return 0;
        int referenceHasCjk = 0;
        foreach (string token in reference)
            if (ContainsCjk(token)) referenceHasCjk++;
        if (referenceHasCjk == 0)
        {
            // 拉丁：不给“错一字”宽限，按词精确比对
            int exact = 0;
            foreach (string token in heard)
                if (reference.Contains(token)) exact++;
            return (double)Math.Min(exact, Math.Min(heard.Count, reference.Count)) /
                   Math.Min(heard.Count, reference.Count);
        }
        if (heard.Count < MinFuzzyTokens) return 0;
        HashSet<char> referenceTails = [];
        foreach (string token in reference) referenceTails.Add(token[^1]);
        int matched = 0;
        foreach (string token in heard)
            if (ContainsCjk(token) && referenceTails.Contains(token[^1])) matched++;
        int denominator = Math.Min(heard.Count, reference.Count);
        return (double)Math.Min(matched, denominator) / denominator;
    }

    /// <summary>
    /// 字符级最长公共子序列占 heard 的比例（0..1）：容忍识别错字与插字，按 heard 长度归一。
    /// heard 归一化后不足 2 字符返回 0。
    /// </summary>
    /// <param name="heard">识别文本</param>
    /// <param name="reference">参考文本（在播的句子）</param>
    /// <returns>LCS 覆盖率 0..1</returns>
    public static double LcsOverlap(string? heard, string? reference)
    {
        string left = Normalize(heard);
        string right = Normalize(reference);
        if (left.Length < 2 || right.Length == 0) return 0;
        int[] previous = new int[right.Length + 1];
        int[] current = new int[right.Length + 1];
        for (int i = 1; i <= left.Length; i++)
        {
            for (int j = 1; j <= right.Length; j++)
            {
                current[j] = left[i - 1] == right[j - 1]
                    ? previous[j - 1] + 1
                    : Math.Max(previous[j], current[j - 1]);
            }
            (previous, current) = (current, previous);
            Array.Clear(current);
        }
        return (double)previous[right.Length] / left.Length;
    }

    // 短句里出现这些词才算明确的插话指令，不按回声碎片丢掉
    private static readonly string[] InterruptCommands =
    [
        "停", "别", "不", "等", "算了", "暂停", "打断", "闭嘴", "住口", "住手", "好了", "行了", "够了", "可以了",
        "换个", "换一个", "重来", "纠正", "stop", "wait", "no", "cancel", "holdon"
    ];

    /// <summary>是否带明确的插话指令词（短句免于最小内容长度过滤）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>含插话指令返回 true</returns>
    public static bool HasInterruptCommand(string? text)
    {
        string normalized = Normalize(text);
        if (normalized.Length == 0) return false;
        foreach (string command in InterruptCommands)
            if (normalized.Contains(command, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>播报中自动打断的唤醒词门控：识别文本归一化后包含任一唤醒词（≥2 字）才算命中</summary>
    /// <param name="text">复核识别文本</param>
    /// <param name="wakeWords">唤醒词（如当前角色名）</param>
    /// <returns>命中返回 true</returns>
    public static bool ContainsWakeWord(string? text, IReadOnlyList<string> wakeWords)
    {
        string normalized = Normalize(text);
        if (normalized.Length == 0) return false;
        for (int i = 0; i < wakeWords.Count; i++)
        {
            string target = Normalize(wakeWords[i]);
            if (target.Length >= 2 && normalized.Contains(target, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>把唤醒词（及紧跟其后的句读）从识别文本中去掉，用于「喊名字+正文」这类新话轮</summary>
    /// <param name="text">识别文本</param>
    /// <param name="wakeWords">唤醒词</param>
    /// <returns>去掉唤醒词后的文本；仅唤醒词时返回空串</returns>
    public static string StripWakeWords(string? text, IReadOnlyList<string> wakeWords)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string result = text;
        for (int i = 0; i < wakeWords.Count; i++)
        {
            string word = wakeWords[i]?.Trim() ?? "";
            if (word.Length == 0) continue;
            result = result.Replace(word, "", StringComparison.OrdinalIgnoreCase);
        }
        result = result.Trim();
        result = result.TrimStart('，', ',', '。', '.', '、', '！', '!', '？', '?', '；', ';', '：', ':', ' ', '\u3000');
        if (result.Length == 0) return "";
        if (result.Trim().Length == 0) return "";
        // 只有标点的残句视为空
        bool hasContent = false;
        foreach (char c in result)
        {
            if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c)) { hasContent = true; break; }
        }
        return hasContent ? result : "";
    }

    /// <summary>
    /// 跨语种幻觉：参考文本以 CJK 为主而 heard 完全不含 CJK（或参考以拉丁为主而 heard 全是 CJK）。
    /// 低信噪比回声常被 ASR 吐成另一种语言的乱串，按回声处理。
    /// </summary>
    /// <param name="heard">识别文本</param>
    /// <param name="reference">参考文本</param>
    /// <returns>跨语种返回 true；任一方没有可比字符时返回 false</returns>
    public static bool IsCrossLanguageHallucination(string? heard, string? reference)
    {
        if (string.IsNullOrWhiteSpace(heard) || string.IsNullOrWhiteSpace(reference)) return false;
        (int referenceCjk, int referenceLatin) = CountScript(reference);
        (int heardCjk, int heardLatin) = CountScript(heard);
        int referenceTotal = referenceCjk + referenceLatin;
        int heardTotal = heardCjk + heardLatin;
        if (referenceTotal == 0 || heardTotal == 0) return false;
        bool referenceIsCjk = referenceCjk * 2 >= referenceTotal; // CJK 占比 ≥ 0.5
        if (referenceIsCjk) return heardCjk == 0 && heardLatin > 0;
        return referenceLatin > 0 && heardLatin == 0 && heardCjk > 0;
    }

    private static bool ContainsCjk(string token)
    {
        foreach (char c in token)
            if ((c >= 0x3400 && c <= 0x4DBF) || (c >= 0x4E00 && c <= 0x9FFF)) return true;
        return false;
    }

    private static (int Cjk, int Latin) CountScript(string text)
    {
        int cjk = 0;
        int latin = 0;
        foreach (char c in text)
        {
            if ((c >= 0x3400 && c <= 0x4DBF) || (c >= 0x4E00 && c <= 0x9FFF)) cjk++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
        }
        return (cjk, latin);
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
