using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UiharuMind.Core.AI.Audio;

/// <summary>一段识别文本是否说完（MostStar 三态口径）</summary>
public enum EUtteranceClosure
{
    /// <summary>终止标点 + 疑问信号：说完且是问句/请求，可立即提交</summary>
    Closed,

    /// <summary>有终止标点但无疑问信号：陈述句，等 join 窗口/force_silence 再交</summary>
    Statement,

    /// <summary>没有终止标点或停在半句尾：没说完，进 join 窗口等续说</summary>
    Incomplete
}

/// <summary>
/// 以文字为准的提交门槛与文本判定：基底翻译自 MostStar text_utils
/// （question_closure 三态、陈述否决、续接词、片段拼接、噪声/乱码/附和词），
/// 疑问信号已收成通用聊天口径（去掉了面试提问词与祈使句）。纯函数、可单测。
/// </summary>
public static class UtteranceText
{
    private const string CjkPattern = @"\u4e00-\u9fff\u3400-\u4dbf\uf900-\ufaff";

    // ---- 归一化（normalize_transcription_for_analysis）----

    private static readonly Regex FillerPrefix = new(
        @"^(?:嗯+|恩+|啊+|呃+|额+|诶+|欸+|唉+|那个|这个|就是|然后|所以|" +
        @"我想想|让我想想|等一下|等会|等会儿|稍等)(?:[\s,，。.!！?？;；:：、]+|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AsrGarbagePunct = new(
        @"(?<=[\u4e00-\u9fffA-Za-z0-9])[？?](?=[\u4e00-\u9fffA-Za-z0-9])",
        RegexOptions.Compiled);

    private static readonly Regex TrailingTechTag = new(
        @"(?:[。.!！?？,，;；:：、\s]|^)(?:JVM|SQL|Redis|Java|Python|MySQL|Kafka|HTTP)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ---- 终止标点与句末语气词 ----

    private static readonly Regex TerminalPunctEnd = new(@"[。．!！?？;；….]$", RegexOptions.Compiled);
    private static readonly Regex TailQuestionParticle = new(@"(?:吗|呢)$", RegexOptions.Compiled);
    private static readonly Regex TailParticleEnd = new(@"(?:吗|呢|吧|么)$", RegexOptions.Compiled);
    private static readonly Regex TailBarParticle = new(@"吧$", RegexOptions.Compiled);
    private static readonly Regex MoNonParticle = new(@"(?:什么|这么|那么|多么|要么|怎么)$", RegexOptions.Compiled);

    private static readonly Regex WhWord = new(
        @"(?:(?<!没)什么|怎么|怎样|如何|为什么|为何|哪(?:个|些|里|儿|种|家|部分)|" +
        @"多少|多久|多大|是否|是不是|有没有|能不能|可不可以|对不对|好不好)",
        RegexOptions.Compiled);

    // ---- 闭合判定用的通用疑问信号 / 选择问 / 英文问 ----

    private static readonly Regex StrictQuestion = new(
        @"(?:(?<!没)什么|怎么|怎样|如何|为什么|为何|" +
        @"哪(?:个|些|里|儿|种|家)?|" +
        @"几(?:点|号|月|年|岁|个|种|次|位)?|" +
        @"多少|多久|多大|是否|是不是|有没有|能不能|可不可以|对不对|好不好)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ChoiceAsk = new(
        @"(?:还是说|是[^。！？]{0,18}还是|[，,、]\s*还是)",
        RegexOptions.Compiled);

    private static readonly Regex EnglishQuestion = new(
        @"(?:^|[，,。；;]\s*)(?:what|how|why|when|where|which|who|whose|can you|could you|" +
        @"would you|do you|did you|have you|are you|is it|tell me about|walk me through|" +
        @"describe|explain)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AskPhraseCue = new(
        @"(?:问一下|问下|我问你)",
        RegexOptions.Compiled);

    private static readonly Regex DeclarativeOverride = new(
        @"(?:我(?:也|其实|根本|确实|只是|就)?(?:没|不|没有)[^，。！？]{0,12}(?:什么|怎么|如何|为什么|哪)" +
        @"|我(?:也|都)?(?:没|不|不太|没有)(?:想明白|确定|清楚|知道|懂|记得|太懂|好说)" +
        @"|(?:也|都|其实)?(?:没|不)什么(?:大不了|特别|关系|问题|用|好|难)" +
        @"|我是这么(?:理解|想|看|做|认为)" +
        @"|所以我才问你" +
        @"|(?:能不能|是不是|会不会|有没有|可不可以)[^，。！？]{2,40}(?:是|属于|算)[^，。！？]{2,40}的$" +
        @"|(?:很|挺|比较|特别)(?:看重|在意|关心|关注)[^，。！？]{0,14}(?:能不能|是不是|有没有))",
        RegexOptions.Compiled);

    private static readonly Regex ClauseSplit = new(@"[，,。！？；;…]", RegexOptions.Compiled);
    private static readonly Regex CommaSplit = new(@"[，,。！？；;…]", RegexOptions.Compiled);

    private static readonly Regex IncompleteTail = new(
        @"(?:因为|所以|然后|但是|并且|或者|以及|如果|比如|例如|就是|那个|这个|首先|其次|再然后|我想问一下|我想了解)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ContinuationPrefix = new(
        @"^(?:就比如|比如说|比如|举个例子|举例来说|也就是说|换句话说|我的意思是|" +
        @"具体的?说|具体来讲|再比如|还有呢|另外|补充一下|我是说)",
        RegexOptions.Compiled);

    private static readonly Regex ClausePunctEnd = new(@"[，,、；;：:]$", RegexOptions.Compiled);

    private static readonly Regex EnumerationTail = new(
        @"(?:^|[，,、；;\s])(?:第[一二三四五六七八九十百\d]+(?:个|点|条|项|步|种|部分)?|首先|其次|再次|另外|还有|一是|二是|三是)$",
        RegexOptions.Compiled);

    // ---- 噪声 / 乱码 / 附和词 ----

    private static readonly Regex AsrNoise = new(
        @"(?:小爱同学|天猫精灵|小度小度|嘿\s*siri|hey\s*siri|导航去|播放音乐|打开空调|关灯)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AckOnly = new(
        @"^(?:(?:哦|噢|喔|嗯|恩|啊|呃|额|诶|欸|唉|呀|哈|嘿|好|行|对|是|的|可以|没问题|" +
        @"OK|Ok|ok|okay|hello|hi|谢谢|多谢|辛苦|收到)[，,。.！!、～~\s]*)+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AsrEnStopword = new(
        @"(?<![A-Za-z])(?:the|this|that|these|those|and|of|is|are|was|were|you|your|i|to|it|" +
        @"does|not|in|on|for|yeah|oh|uh|um)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LatinToken = new(@"[A-Za-z]+", RegexOptions.Compiled);
    private static readonly Regex Vowel = new(@"[aeiouyAEIOUY]", RegexOptions.Compiled);
    private static readonly Regex Repeat3 = new(@"(.)\1\1", RegexOptions.Compiled);
    private static readonly Regex GarbageStrip = new(
        @"[\s，。、？！,.?!;；:：""'“”‘’（）()\[\]—~～…-]", RegexOptions.Compiled);
    private static readonly Regex GarbageQuestionShape = new(
        @"[？?]|吗|呢|什么|怎么|如何|为什么|哪|多少|几点|讲一下|说一下|介绍一下|" +
        @"(?<![A-Za-z])(?:what|how|why|when|where|which|who|can|could|would|" +
        @"do|does|did|is|are)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CjkChar = new($"[{CjkPattern}]", RegexOptions.Compiled);

    // ---- 噪声或附和词 ----

    /// <summary>
    /// 噪声/附和/乱码：归一化后不足两字、填充词表、纯附和词表、设备唤醒词或整段 ASR 乱码。
    /// 命中则不提交（空文本由调用方单独走「没听清」）。
    /// </summary>
    /// <param name="text">识别文本</param>
    /// <returns>应丢弃返回 true</returns>
    public static bool IsNoiseOrAck(string? text) =>
        SpeechOverlap.IsTooShort(text) || SpeechOverlap.IsFillerOnly(text) ||
        IsAckOnly(text) || IsAsrNoiseText(text) || LooksLikeAsrGarbage(text);

    /// <summary>整句只是附和语气词（「哦，好的。」「嗯嗯，行。」）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>纯附和返回 true</returns>
    public static bool IsAckOnly(string? text)
    {
        string normalized = NormalizeForAnalysis(text);
        if (normalized.Length == 0) return true;
        return AckOnly.IsMatch(normalized);
    }

    /// <summary>设备唤醒/语音指令类误识别（小爱同学、导航去、打开空调…）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>是唤醒词返回 true</returns>
    public static bool IsAsrNoiseText(string? text)
    {
        string normalized = NormalizeForAnalysis(text);
        if (normalized.Length == 0) return true;
        return AsrNoise.IsMatch(normalized);
    }

    /// <summary>整段是否像低信噪比下的 ASR 幻觉（纯拉丁碎片/多虚词/高度重复字符）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>像乱码返回 true</returns>
    public static bool LooksLikeAsrGarbage(string? text)
    {
        string raw = (text ?? "").Trim();
        if (raw.Length == 0) return false;
        string core = GarbageStrip.Replace(raw, "");
        if (core.Length < 6) return false;
        if (GarbageQuestionShape.IsMatch(raw)) return false;

        int cjk = CjkChar.Matches(core).Count;
        int cjkRatio = cjk / Math.Max(1, core.Length);
        if (cjk == 0)
        {
            (int tokenCount, double noiseRatio) = LatinNoiseRatio(raw);
            if (tokenCount >= 3 && noiseRatio >= 1.0 / 3) return true;
            List<string> words = [];
            foreach (Match m in LatinToken.Matches(raw)) words.Add(m.Value.ToLowerInvariant());
            if (words.Count < 3) return false;
            HashSet<string> distinctWords = new(words, StringComparer.Ordinal);
            return (double)distinctWords.Count / words.Count < 0.4;
        }
        int enStop = AsrEnStopword.Matches(raw).Count;
        double uniqRatio = DistinctRatio(core);
        if (cjkRatio < 0.5)
        {
            (int tokenCount, double noiseRatio) = LatinNoiseRatio(raw);
            if (tokenCount >= 3 && noiseRatio >= 1.0 / 3) return true;
        }
        if (enStop >= 2 && cjkRatio < 0.72 && core.Length >= 10) return true;
        double uniqLimit = core.Length <= 60 ? 0.40 : 0.25;
        return uniqRatio < uniqLimit && cjkRatio > 0.5 && core.Length >= 8;
    }

    // ---- 归一化与续接 ----

    /// <summary>归一化分析文本：去开头填充词、去孤立问号、折叠空白、去首尾标点与句末技术标签</summary>
    /// <param name="text">原文本</param>
    /// <returns>归一化文本</returns>
    public static string NormalizeForAnalysis(string? text)
    {
        string t = (text ?? "").Trim();
        string prev;
        do
        {
            prev = t;
            t = FillerPrefix.Replace(t, "").Trim();
        } while (t.Length > 0 && t != prev);

        t = AsrGarbagePunct.Replace(t, "");
        t = Regex.Replace(t, @"\s+", " ");
        t = t.Trim(' ', '\t', '\r', '\n', ',', '，', '。', '.', '!', '！', '?', '？', ';', '；', ':', '：', '、');
        t = TrailingTechTag.Replace(t, "");
        return t.Trim(' ', '\t', '\r', '\n', ',', '，', '。', '.', '!', '！', '?', '？', ';', '；', ':', '：', '、');
    }

    /// <summary>是否以「就比如说 / 换句话说」这类续接词开头（窗口内续说判定用）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>续接开头返回 true</returns>
    public static bool StartsWithContinuation(string? text)
    {
        string normalized = NormalizeForAnalysis(text).TrimStart('，', ',', '、', ' ');
        if (normalized.Length == 0) return false;
        return ContinuationPrefix.IsMatch(normalized);
    }

    /// <summary>
    /// 是否有强续说信号：末尾逗号/顿号/分号/冒号、半句尾（因为/但是/然后…）、列举未完（第一、/第一点/还有…），
    /// 或以续接词开头（就比如说…）。仅供判停等待窗分级，不改 <see cref="Classify"/> 的三态结果。
    /// </summary>
    /// <param name="text">识别文本</param>
    /// <returns>有强续说信号返回 true</returns>
    public static bool HasStrongContinuationCue(string? text)
    {
        string raw = (text ?? "").Trim();
        if (raw.Length == 0) return false;
        if (ClausePunctEnd.IsMatch(raw)) return true;

        string normalized = NormalizeForAnalysis(raw);
        // 归一化会剥掉开头的纯连接词（「然后」「所以」「那个」），剥空时回退原文再判半句尾
        string core = normalized.Length > 0 ? normalized : raw;
        if (IncompleteTail.IsMatch(core)) return true;
        if (EnumerationTail.IsMatch(core)) return true;
        return StartsWithContinuation(raw);
    }

    // ---- 三态闭合（question_closure）----

    /// <summary>
    /// 三态闭合判定：Closed（终止标点/收尾语气词 + 疑问信号）可立即提交；
    /// Statement（有终止标点无疑问信号）与 Incomplete（无终止标点或半句尾）都等续说。
    /// </summary>
    /// <param name="text">识别文本</param>
    /// <returns>闭合状态</returns>
    public static EUtteranceClosure Classify(string? text)
    {
        string raw = (text ?? "").Trim();
        if (raw.Length == 0) return EUtteranceClosure.Incomplete;
        string normalized = NormalizeForAnalysis(raw);
        if (normalized.Length == 0) return EUtteranceClosure.Incomplete;

        bool hasQuestionMark = raw.IndexOf('？') >= 0 || raw.IndexOf('?') >= 0;
        bool declarative = IsDeclarativeStatement(normalized) && !hasQuestionMark;
        bool hasCue = !declarative && HasQuestionCue(normalized);
        bool hasTailQuestion = !declarative && HasTailQuestionSignal(normalized);
        bool terminalPunct = EndsWithTerminalPunct(raw);
        bool terminal = terminalPunct || TailParticleEnd.IsMatch(normalized);

        // 半句尾只在没有终止标点、也没有问号时才判没说完（「就是这个。」仍算完整陈述）
        if (IncompleteTail.IsMatch(normalized) && !hasQuestionMark && !terminalPunct)
            return EUtteranceClosure.Incomplete;
        // 强疑问信号（问号/疑问词/句末语气词）即使没标点也算闭合（聊天里「这个怎么用」）
        if (hasQuestionMark || hasCue || hasTailQuestion) return EUtteranceClosure.Closed;
        if (!terminal) return EUtteranceClosure.Incomplete;
        return EUtteranceClosure.Statement;
    }

    /// <summary>是否已闭合（Closed 可立即提交）；Statement/Incomplete 都返回 false</summary>
    /// <param name="text">识别文本</param>
    /// <returns>Closed 返回 true</returns>
    public static bool IsStructurallyComplete(string? text) => Classify(text) == EUtteranceClosure.Closed;

    /// <summary>文本是否以终止标点收尾（。．!！?？;；….）</summary>
    /// <param name="text">文本</param>
    /// <returns>有终止标点返回 true</returns>
    public static bool EndsWithTerminalPunct(string? text)
    {
        string t = (text ?? "").Trim();
        return t.Length > 0 && TerminalPunctEnd.IsMatch(t);
    }

    // 只看末尾分句是否在提问（兜底结算/长独白时用）
    /// <summary>只看末尾分句是否在提问（长独白/兜底结算用，避免前文疑问词误判）</summary>
    /// <param name="text">识别文本</param>
    /// <returns>末尾在提问返回 true</returns>
    public static bool LooksLikeQuestionTail(string? text)
    {
        string raw = (text ?? "").Trim();
        if (raw.Length == 0) return false;
        if (raw.IndexOf('？') >= 0 || raw.IndexOf('?') >= 0) return true;
        string normalized = NormalizeForAnalysis(raw);
        if (normalized.Length == 0) return false;
        string[] parts = ClauseSplit.Split(normalized);
        List<string> clauses = [];
        foreach (string p in parts)
        {
            string c = p.Trim();
            if (c.Length > 0) clauses.Add(c);
        }
        if (clauses.Count == 0) return false;
        string tail = clauses[^1];
        if (tail.Length < 6 && clauses.Count > 1) tail = clauses[^2] + tail;
        if (IsDeclarativeStatement(tail)) return false;
        if (HasQuestionCue(tail)) return true;
        if (clauses.Count > 1 && !IsDeclarativeStatement(clauses[^2]))
            return HasQuestionCue(clauses[^2]);
        return false;
    }

    // 统一的问句信号判定（不含问号，问号由调用方先判）
    private static bool HasQuestionCue(string normalized) =>
        StrictQuestion.IsMatch(normalized) ||
        HasTailQuestionSignal(normalized) ||
        ChoiceAsk.IsMatch(normalized) ||
        EnglishQuestion.IsMatch(normalized) ||
        AskPhraseCue.IsMatch(normalized);

    // 句末语气词能否构成疑问信号（吧 需与末分句疑问词共现，么 本身即疑问）
    private static bool HasTailQuestionSignal(string text)
    {
        string t = (text ?? "").Trim().TrimEnd('，', ',', '。', '.', '!', '！', '?', '？', ';', '；', ':', '：', '、', '…', ' ');
        if (t.Length == 0) return false;
        if (TailQuestionParticle.IsMatch(t)) return true;
        if (t.EndsWith('么')) return !MoNonParticle.IsMatch(t);
        if (!TailBarParticle.IsMatch(t)) return false;
        string lastClause = LastClause(t);
        return WhWord.IsMatch(lastClause[..^1]);
    }

    // 陈述句否决：带疑问词但明确不是提问的形状（只看末分句尾部 20 字）
    private static bool IsDeclarativeStatement(string normalized)
    {
        string last = LastClause(normalized);
        string tail = last.Length > 20 ? last[^20..] : last;
        return DeclarativeOverride.IsMatch(tail);
    }

    private static string LastClause(string normalized)
    {
        string[] parts = CommaSplit.Split(normalized);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i].Trim();
            if (p.Length > 0) return p;
        }
        return normalized;
    }

    // ---- 片段拼接（join_transcription_fragments）----

    /// <summary>把同一句被 STT 分段重识别的片段拼起来，前后缀重叠部分去重（英文间补空格）</summary>
    /// <param name="parts">按时间顺序的识别片段</param>
    /// <returns>拼接后的文本</returns>
    public static string JoinFragments(IEnumerable<string> parts)
    {
        List<string> qs = [];
        foreach (string p in parts)
        {
            string trimmed = (p ?? "").Trim();
            if (trimmed.Length > 0) qs.Add(trimmed);
        }
        if (qs.Count == 0) return "";
        string acc = qs[0];
        for (int i = 1; i < qs.Count; i++)
        {
            string q = qs[i];
            int overlap = SuffixPrefixOverlapLength(acc, q);
            if (overlap > 0)
            {
                q = q[overlap..].TrimStart();
                if (q.Length == 0) continue;
            }
            bool needSpace = Regex.IsMatch(acc, @"[a-zA-Z0-9]$") && Regex.IsMatch(q, @"^[a-zA-Z0-9]");
            acc = needSpace ? $"{acc} {q}" : $"{acc}{q}";
        }
        return acc.Trim();
    }

    /// <summary>前一段的后缀与后一段的前缀的最长重叠长度（最多 32 字，需有足够信息量）</summary>
    /// <param name="prev">前一段</param>
    /// <param name="cur">后一段</param>
    /// <returns>重叠字符数；无重叠返回 0</returns>
    public static int SuffixPrefixOverlapLength(string? prev, string? cur)
    {
        string left = (prev ?? "").Trim();
        string right = (cur ?? "").Trim();
        if (left.Length == 0 || right.Length == 0) return 0;
        int max = Math.Min(Math.Min(left.Length, right.Length), 32);
        for (int size = max; size > 0; size--)
        {
            if (left[^size..] != right[..size]) continue;
            if (SignificantLength(right[..size]) >= 4 || size >= 6) return size;
        }
        return 0;
    }

    /// <summary>有效字符数（CJK/字母/数字，标点空白不算）</summary>
    /// <param name="text">文本</param>
    /// <returns>有效字符数</returns>
    public static int SignificantLength(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 0;
        foreach (char c in text)
        {
            if ((c >= 0x4e00 && c <= 0x9fff) || (c >= 0x3400 && c <= 0x4dbf) ||
                (c >= 0xf900 && c <= 0xfaff) ||
                (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                count++;
        }
        return count;
    }

    private static (int TokenCount, double NoiseRatio) LatinNoiseRatio(string raw)
    {
        MatchCollection tokens = LatinToken.Matches(raw ?? "");
        if (tokens.Count < 2) return (tokens.Count, 0);
        int bad = 0;
        foreach (Match m in tokens)
            if (IsLatinNoiseToken(m.Value)) bad++;
        return (tokens.Count, (double)bad / tokens.Count);
    }

    private static bool IsLatinNoiseToken(string token)
    {
        if (token.Length > 16) return true;
        if (token.Length < 3) return false;
        if (Repeat3.IsMatch(token)) return true;
        if (token == token.ToUpperInvariant()) return false;
        return !Vowel.IsMatch(token);
    }

    private static double DistinctRatio(string core)
    {
        HashSet<char> set = [];
        foreach (char c in core) set.Add(c);
        return (double)set.Count / Math.Max(1, core.Length);
    }
}
