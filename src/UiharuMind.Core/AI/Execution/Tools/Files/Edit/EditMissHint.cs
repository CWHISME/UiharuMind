/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Text;

namespace UiharuMind.Core.AI.Execution.Files;

/// <summary>
/// Edit 的 oldString 没找到时的话术：在标准提示后附上「最近的整块」与逐行对照，让模型一步改对，而不是反复读抄。
///
/// 两种对齐取更能解释差异的那个：
/// <list type="bullet">
/// <item>等长窗口：oldString 逐行贴着文件滑，按字符编辑距离评分。错字、整段改写、只差缩进都靠它——
/// 单行级评分会把「内容全等、只差缩进」的行输给远处一句相近的注释，块级才回得到同一个地方。</item>
/// <item>带缺行/多行的行对齐：中间多抄一行或漏抄一行时，等长窗口后半段整体错位，会被远处一个长得像的方法抢走。
/// 这一轮按行计代价（相同 0，改写、多出、缺失各 1），把多出与缺失的行单独标出来。</item>
/// </list>
/// 逐行预览里连续 [ok] 行折叠成摘要——那些行模型自己刚发过，原样返回纯属双倍浪费。
/// </summary>
internal static class EditMissHint
{
    private const int MaxBlockLines = 40; //最多评多少行的块：再大就放弃，评分随块行数变慢
    private const int MaxShownRows = 20; //最多列出多少条对照，超出折叠
    private const int MaxLineChars = 200; //超长行算编辑距离不划算，不做候选
    private const int MaxFallbackLines = 5; //退路提示最多列几个候选行，够指路不再多花 token
    private const int MinProbeChars = 6; //短于此的片段满文件都是，指了等于没指
    private const int MaxProbeChars = 40; //超长行只取头尾，别把整行塞进探针
    private const int MaxApproxProbes = 2; //精确命中为零时最多做几条单行近似，评分带剪枝仍不便宜

    /// <summary>
    /// 组装 NotFound 话术
    /// </summary>
    /// <param name="index">第几条编辑</param>
    /// <param name="oldString">要对着找的原文；<paramref name="segment"/> 不为 0 时是其中一段</param>
    /// <param name="label">出现在话术里的文件名</param>
    /// <param name="fileLines">文件逐行正文（不含行终止符）</param>
    /// <param name="segment">段号：0 整串 oldString；1 开头一段；k ≥ 2 第 k 段</param>
    /// <param name="firstLine">候选只在这个行号（1 起算）之后找，与定位器的搜索域一致；不限定时传 1</param>
    /// <param name="fragment">这一段是行内片段（记号没独占一行）：前后换行不算内容，比较按「行里是否含有」</param>
    /// <returns>给模型的话术</returns>
    public static string Build(int index, string oldString, string label, IReadOnlyList<string> fileLines,
        int segment = 0, int firstLine = 1, bool fragment = false)
    {
        Naming naming = segment == 0 ? Naming.ForWhole(index) : Naming.ForSegment(index, segment);
        string[] all = fileLines.Select(l => l.TrimEnd()).ToArray();
        int skip = Math.Clamp(firstLine - 1, 0, all.Length);
        var context = new HintContext(label, naming, skip, all);

        // 行内片段常带前导换行（记号写在行尾），留着会让首行成空串
        string text = fragment ? oldString.Trim('\n') : oldString;
        string[] anchors = text.Split('\n').Select(a => a.TrimEnd()).ToArray();
        // 镜像 LocateByLineWindow：尾随换行产生的空末段只表示「连换行一起换」，不参与评分
        if (anchors.Length > 1 && anchors[^1].Length == 0) anchors = anchors[..^1];

        // 开头一段已经在文件末尾：这一段不可能落在它之后（整串与头段自身也会把 firstLine 传成 1，别把空文件卷进来）
        if (segment >= 2 && firstLine > all.Length)
        {
            string move = "把这一段挪到开头一段之前，或者换一个更靠前的开头一段。";
            return BeforeSearch(anchors, all, all.Length, fragment) is { } above
                ? $"{naming.Short}原文就在第 {above.Line} 行（{RowSummary(anchors.Length, fragment)}{Plural(above.Count)}），"
                  + $"而开头一段已经是文件末尾（第 {all.Length} 行）——{move}"
                : $"{naming.Short}不可能在开头一段之后找到：开头一段已经是文件末尾（第 {all.Length} 行），"
                  + $"后面没有内容可找。{move}";
        }

        (int Line, int Count)? before = skip > 0 ? BeforeSearch(anchors, all, skip, fragment) : null;

        // 评不了分的情况给不出候选：指路 Read；搜索起点之前那处原文也算有用的线索
        if (anchors.Length == 0 || anchors.Length > MaxBlockLines
            || anchors.Any(a => a.Length > MaxLineChars) || anchors.All(a => a.Length == 0))
        {
            return before is { } far
                ? BeforeSearchReason(context, far.Line, far.Count, anchors.Length, firstLine, fragment)
                : WithoutCandidate(context, anchors);
        }

        // 候选只从定位器搜过的区里挑：搜索起点之前的文本算「没找到」但不该占候选表
        string[] file = all[skip..];
        Alignment? window = AlignByWindow(anchors, file);
        Alignment? gapped = anchors.Length >= 3 ? AlignWithGaps(anchors, file) : null;
        // 行对齐只在它真的用到了缺行/多行、且比等长窗口少解释不了的行时才采用
        Alignment? best = gapped != null && (window == null || gapped.Unmatched < window.Unmatched) ? gapped : window;

        if (best == null)
        {
            // 搜过的区里没有像样的候选：搜索起点之前那处才该当主语
            return before is { } only
                ? BeforeSearchReason(context, only.Line, only.Count, anchors.Length, firstLine, fragment)
                : WithoutCandidate(context, anchors);
        }

        string message = WithCandidate(context) + Render(best, anchors, file, context);
        // 域内已有候选时，上方那处只当附注：主结论交给表
        return before is { } near ? message + BeforeSearchNote(context, near.Line, near.Count) : message;
    }

    /// <summary>搜索起点之前有没有这一段原文（行内片段比「行里含有」，整行比整行）</summary>
    private static (int Line, int Count)? BeforeSearch(string[] anchors, string[] file, int limit, bool fragment)
    {
        // 空段、全空行：「原文就在第 N 行」说了也没用。行数不卡 MaxBlockLines——候选表给不了时这句更有用
        if (anchors.Length == 0 || anchors.All(a => a.Length == 0)) return null;

        List<int> hits = [];
        if (fragment)
        {
            string piece = string.Join('\n', anchors);
            for (int i = 0; i < limit; i++)
            {
                if (file[i].Contains(piece, StringComparison.Ordinal)) hits.Add(i);
            }
        }
        else
        {
            for (int start = 0; start + anchors.Length <= limit; start++)
            {
                bool same = true;
                for (int i = 0; i < anchors.Length && same; i++)
                    same = EditLocator.LineEquals(file[start + i].AsSpan(), anchors[i].AsSpan());

                if (same) hits.Add(start);
            }
        }

        // 报最靠下的一处：它离开头一段最近，多半才是目标
        return hits.Count == 0 ? null : (hits[^1] + 1, hits.Count);
    }

    /// <summary>搜索起点之前那处原文，充当主结论时</summary>
    private static string BeforeSearchReason(HintContext context, int line, int count, int rows, int firstLine,
        bool fragment) =>
        $"{context.Naming.Short}原文就在第 {line} 行（{RowSummary(rows, fragment)}{Plural(count)}），"
        + $"但省略记号只从第 {firstLine} 行往后找——检查两段顺序、开头一段是否选错了地方，或者这一段本来就写错了。";

    /// <summary>「完全一致」的说法：行内片段比的是行内，整行比的是整行</summary>
    private static string RowSummary(int rows, bool fragment) => fragment ? "这一行里就是它" : $"{rows} 行完全一致";

    /// <summary>域内已有候选时的附注：不抢主结论，只把「上方还有一处」说清</summary>
    private static string BeforeSearchNote(HintContext context, int line, int count) =>
        $"\n另外，{context.Naming.Short}原文也在第 {line} 行（搜索起点之前{Plural(count)}）；省略记号没有往那里找。";
    private static string Plural(int count) => count > 1 ? $"，共 {count} 处，这里是最靠下的一处" : string.Empty;

    /// <summary>有候选时的话术：引到下面的「最接近的匹配」对照表</summary>
    private static string WithCandidate(HintContext context) =>
        $"{context.Naming.Where}在 '{context.Label}' 中没有找到，空白和换行也算在内。"
        + $"照下面「最接近的匹配」修正 {context.Naming.Subject}；只有位置不明确时，"
        + $"才 `{FileToolNames.Read}` 提示位置附近的一小段——不要重读整个文件。\n";

    /// <summary>
    /// 给不出整块候选时的话术：报文件行数、oldString 行数，再用锚点片段找几处「可能相关」的行给 Read 落点。
    /// 片段命中不等于整块匹配，必须说清这是线索，免得模型照着一处片段就认定位置。
    /// </summary>
    private static string WithoutCandidate(HintContext context, string[] anchors)
    {
        string head = $"{context.Naming.Where}在 '{context.Label}' 中没有找到，空白和换行也算在内。"
                      + $"文件共 {context.All.Length} 行，这段有 {anchors.Length} 行。";

        // 锚点里取够长、非空的片段。长行取头/中/尾三截：模型抄错时错字常在行首或中间，
        // 只取头尾会漏掉「const 少了/多了」这类最常见的差一行。按 UTF-16 边界截，别把代理对劈开。
        HashSet<string> probes = [];
        foreach (string anchor in anchors)
        {
            string trimmed = anchor.Trim();
            if (trimmed.Length < MinProbeChars) continue;
            if (trimmed.Length <= MaxProbeChars) probes.Add(trimmed);
            else
            {
                probes.Add(Clip(trimmed, 0, MaxProbeChars));
                probes.Add(Clip(trimmed, trimmed.Length / 2 - MaxProbeChars / 2, trimmed.Length / 2 + MaxProbeChars / 2));
                probes.Add(Clip(trimmed, trimmed.Length - MaxProbeChars, trimmed.Length));
            }
        }

        if (probes.Count == 0)
            return head + "这段原文每行都太短或全是空行，没法按内容定位——"
                          + $"补上前后几行再试；要追加到末尾就 `{FileToolNames.Read}` 最后几行，拿末尾那段作原文。";

        // 只从搜索起点往后找：省略记号拆段时起点之前的命中属于上一段，指过去只会误导。
        // 命中一处就停，不为计数跑满整行；报给模型的行号是文件行号（context.All 的下标 + 1）。
        var hits = new List<int>();
        for (int i = context.Skip; i < context.All.Length; i++)
        {
            string line = context.All[i];
            if (probes.Any(p => line.Contains(p, StringComparison.Ordinal))) hits.Add(i + 1);
        }

        // 字面全不中时，拿头两条探针做单行近似——整块评分过不了门槛的差异，「少个 const」这类单行仍认得出
        bool approximate = false;
        if (hits.Count == 0)
        {
            string[] after = context.All[context.Skip..];
            foreach (string probe in probes.Take(MaxApproxProbes))
            {
                if (NearestLine(probe, after) is { } near) hits.Add(context.Skip + near);
            }
            hits = hits.Distinct().OrderBy(line => line).ToList();
            approximate = true;
        }

        if (hits.Count == 0)
            return head + $"这段里的片段在文件中一处都没有——多半抄错了文件或用了旧版本，"
                          + $"先 `{FileToolNames.Read}` 文件开头确认内容，再照原文重发。";

        string where = string.Join("、", hits.Take(MaxFallbackLines).Select(line => $"第 {line} 行"));
        if (hits.Count > MaxFallbackLines) where += $" 等 {hits.Count} 处";
        string nature = approximate ? "有相近的行" : "出现过";
        return head + $"这段里的片段在 {where} {nature}——这只是定位线索，不代表整段就在那里。"
                    + $"请 `{FileToolNames.Read}` 这些行附近的一小段，照着文件里的原文重发——不要重读整个文件。";
    }

    /// <summary>单行近似定位：只认够像的一行，返回区内的 1 起算行号，没有就 null</summary>
    private static int? NearestLine(string probe, string[] file)
    {
        // 短探针的半个长度太松（6 字探针预算 6，满文件都「相近」）；三分之一 + 至少 2 才够指路
        int budget = Math.Max(2, probe.Length / 3);
        int bestLine = -1;
        int bestCost = budget + 1;
        for (int i = 0; i < file.Length; i++)
        {
            string line = file[i];
            if (line.Length == 0 || line.Length > MaxLineChars) continue;
            int cost = DamerauLevenshtein(probe, line, budget);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestLine = i + 1;
                if (cost == 0) break;
            }
        }

        return bestLine < 0 || bestCost > budget ? null : bestLine;
    }

    /// <summary>按 UTF-16 边界截取，避免把代理对劈成两个孤立代理</summary>
    private static string Clip(string s, int start, int end)
    {
        if (start > 0 && char.IsHighSurrogate(s[start]) && char.IsLowSurrogate(s[start - 1])) start++;
        if (end < s.Length && char.IsLowSurrogate(s[end]) && char.IsHighSurrogate(s[end - 1])) end--;
        return s[start..end];
    }

    #region 对齐

    /// <summary>等长窗口：逐窗按字符编辑距离评分，同分保留更早的窗口</summary>
    private static Alignment? AlignByWindow(string[] anchors, string[] file)
    {
        int bestStart = -1;
        int bestCost = int.MaxValue;
        for (int start = 0; start + anchors.Length <= file.Length; start++)
        {
            int cost = 0;
            for (int i = 0; i < anchors.Length && cost < bestCost; i++)
            {
                string candidate = file[start + i];
                if (candidate.Length > MaxLineChars)
                {
                    cost = int.MaxValue;
                    break;
                }

                if (Classify(anchors[i], candidate) == EStep.Diff) cost += DamerauLevenshtein(anchors[i], candidate);
            }

            if (cost >= bestCost) continue;
            bestCost = cost;
            bestStart = start;
        }

        // 整块距离和超过锚字符数一半才算「不够像」，避免短行全相似误报
        if (bestStart < 0 || bestCost > anchors.Sum(a => a.Length) / 2) return null;

        var steps = new List<Step>(anchors.Length);
        for (int i = 0; i < anchors.Length; i++)
        {
            steps.Add(new Step(Classify(anchors[i], file[bestStart + i]), i, bestStart + i));
        }

        return new Alignment(steps);
    }

    /// <summary>
    /// 带缺行/多行的行对齐（半全局：oldString 必须整段对上，文件里起止自由）。
    /// 先滚动数组找最便宜的终点，再只在终点附近建全表回溯——总代价 ≤ 块长，对齐跨度就不会超过两倍块长
    /// </summary>
    private static Alignment? AlignWithGaps(string[] anchors, string[] file)
    {
        int n = anchors.Length;
        int m = file.Length;
        if (m == 0) return null;

        int[] anchorHash = anchors.Select(a => string.GetHashCode(a.AsSpan().Trim())).ToArray();
        int[] fileHash = file.Select(f => string.GetHashCode(f.AsSpan().Trim())).ToArray();

        bool Same(int i, int j) => anchorHash[i] == fileHash[j] && anchors[i].AsSpan().Trim().SequenceEqual(file[j].AsSpan().Trim());

        // 第一遍：滚动数组求每个终点的最小代价
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int diagonal = prev[j - 1] + (Same(i - 1, j - 1) ? 0 : 1);
                curr[j] = Math.Min(diagonal, Math.Min(prev[j] + 1, curr[j - 1] + 1));
            }

            (prev, curr) = (curr, prev);
        }

        int end = 0;
        for (int j = 1; j <= m; j++)
        {
            if (prev[j] < prev[end]) end = j;
        }

        int cost = prev[end];
        if (cost == 0 || cost * 2 > n) return null; // 一半以上的行都对不上，不算候选

        // 第二遍：终点附近建全表回溯
        int lo = Math.Max(0, end - n - cost);
        int width = end - lo;
        var table = new int[n + 1, width + 1];
        for (int i = 1; i <= n; i++)
        {
            table[i, 0] = i;
            for (int j = 1; j <= width; j++)
            {
                int diagonal = table[i - 1, j - 1] + (Same(i - 1, lo + j - 1) ? 0 : 1);
                table[i, j] = Math.Min(diagonal, Math.Min(table[i - 1, j] + 1, table[i, j - 1] + 1));
            }
        }

        // 回溯时同代价优先走对角（改写比「多一行 + 缺一行」好读）
        var steps = new List<Step>();
        int ai = n;
        int fj = width;
        while (ai > 0)
        {
            bool same = fj > 0 && Same(ai - 1, lo + fj - 1);
            if (fj > 0 && table[ai, fj] == table[ai - 1, fj - 1] + (same ? 0 : 1))
            {
                EStep kind = same ? Classify(anchors[ai - 1], file[lo + fj - 1]) : EStep.Diff;
                steps.Add(new Step(kind, ai - 1, lo + fj - 1));
                ai--;
                fj--;
            }
            else if (table[ai, fj] == table[ai - 1, fj] + 1)
            {
                steps.Add(new Step(EStep.Extra, ai - 1, -1));
                ai--;
            }
            else
            {
                steps.Add(new Step(EStep.Missing, -1, lo + fj - 1));
                fj--;
            }
        }

        steps.Reverse();
        var alignment = new Alignment(steps);
        // 没用上缺行/多行就是等长窗口的形状，交给按字符评分的那一轮；对上的全是空行、括号这类也不算
        bool hasGap = steps.Any(s => s.Kind is EStep.Extra or EStep.Missing);
        bool anchoredByContent = steps.Any(s => s.Kind != EStep.Diff && s.Anchor >= 0 && s.File >= 0
                                                && anchors[s.Anchor].Trim().Length > 3);
        return hasGap && anchoredByContent ? alignment : null;
    }

    private static EStep Classify(string anchor, string candidate)
    {
        if (anchor == candidate) return EStep.Exact;
        return anchor.AsSpan().Trim().SequenceEqual(candidate.AsSpan().Trim()) ? EStep.Whitespace : EStep.Diff;
    }

    #endregion

    #region 话术

    private static string Render(Alignment alignment, string[] anchors, string[] file, HintContext context)
    {
        List<Step> steps = alignment.Steps;

        var sb = new StringBuilder();
        sb.Append($"最接近的匹配：第 {context.Line(alignment.StartLine)} 行"
                  + $"（{alignment.ContentMatched}/{anchors.Length} 行内容一致）");

        List<string> rows = BuildRows(steps, anchors, file, context);
        int shown = Math.Min(rows.Count, MaxShownRows);
        for (int k = 0; k < shown; k++)
        {
            sb.Append($"\n   {rows[k]}");
        }

        if (rows.Count > shown) sb.Append($"\n   …（还有 {rows.Count - shown} 条未列出）");

        string? overrun = DescribeOverrun(steps, anchors, file, context);
        if (overrun != null) return sb.Append('\n').Append(overrun).ToString();

        if (alignment.HasGap) return sb.Append('\n').Append(DescribeGaps(alignment, context)).ToString();

        Step firstFix = steps.FirstOrDefault(s => s.Kind != EStep.Exact);
        if (firstFix.Kind != EStep.Exact)
        {
            string expected = anchors[firstFix.Anchor];
            string found = file[firstFix.File];
            sb.Append($"\n第 {context.Line(firstFix.File + 1)} 行：{context.Naming.Wrote} '{Clamp(expected)}'，文件里是 '{Clamp(found)}'");
            sb.Append(firstFix.Kind == EStep.Diff ? "——内容不同。" : DescribeWhitespaceDiff(expected, found));
        }

        return sb.ToString();
    }

    /// <summary>连续 [ok]（≥2 行）折叠成摘要；差异行把模型自己那行也摆出来——只给文件侧，模型会对着刚读到的正文说服自己「明明一致」</summary>
    private static List<string> BuildRows(List<Step> steps, string[] anchors, string[] file, HintContext context)
    {
        var rows = new List<string>();
        int idx = 0;
        while (idx < steps.Count)
        {
            Step step = steps[idx];
            if (step.Kind == EStep.Exact)
            {
                int runStart = idx;
                while (idx < steps.Count && steps[idx].Kind == EStep.Exact) idx++;
                int runLen = idx - runStart;
                if (runLen >= 2)
                {
                    rows.Add($"{context.Line(steps[runStart].File + 1)}-{context.Line(steps[idx - 1].File + 1)} [ok]（{runLen} 行）");
                    continue;
                }

                idx = runStart;
            }

            rows.Add(step.Kind switch
            {
                EStep.Exact => $"{context.Line(step.File + 1)} [ok] {Clamp(file[step.File])}",
                EStep.Whitespace => $"{context.Line(step.File + 1)} [ws] {Clamp(file[step.File])}",
                EStep.Diff => $"{context.Line(step.File + 1)} [diff] {Clamp(file[step.File])}\n"
                              + $"      {context.Naming.Short}第 {step.Anchor + 1} 行：{Clamp(anchors[step.Anchor])}",
                EStep.Missing => $"{context.Line(step.File + 1)} [missing] {Clamp(file[step.File])}",
                _ => $"[extra] {context.Naming.Short}第 {step.Anchor + 1} 行：{Clamp(anchors[step.Anchor])}",
            });
            idx++;
        }

        return rows;
    }

    /// <summary>
    /// 差异全在 oldString 头部或尾部、其余逐字相同：多半是多带了文件里没有的行（以为后面还有一个方法、前面还有一行注释），
    /// 直说「超出了实际文本」，比逐行 expected/found 更难被模型否掉。只是错字（secon / second）不算
    /// </summary>
    private static string? DescribeOverrun(List<Step> steps, string[] anchors, string[] file, HintContext context)
    {
        if (steps.Any(s => s.Kind is EStep.Whitespace or EStep.Missing)) return null;
        int exact = steps.Count(s => s.Kind == EStep.Exact);
        int off = steps.Count - exact;
        if (exact == 0 || off == 0) return null;

        int firstOff = steps.FindIndex(s => s.Kind != EStep.Exact);
        int lastOff = steps.FindLastIndex(s => s.Kind != EStep.Exact);
        if (lastOff - firstOff + 1 != off) return null; // 差异不连续
        foreach (Step step in steps.Where(s => s.Kind == EStep.Diff))
        {
            string anchor = anchors[step.Anchor].Trim();
            string found = file[step.File].Trim();
            if (DamerauLevenshtein(anchor, found) * 2 <= Math.Max(anchor.Length, found.Length)) return null;
        }

        int n = anchors.Length;
        string pronoun = off == 1 ? "这一行" : $"这 {off} 行";
        if (lastOff == steps.Count - 1)
        {
            int matchedEnd = context.Line(steps[firstOff - 1].File + 1);
            string next = steps[firstOff - 1].File + 1 < file.Length
                ? $"第 {matchedEnd} 行之后文件接着是 '{Clamp(file[steps[firstOff - 1].File + 1])}'"
                : $"文件到第 {matchedEnd} 行就结束了";
            return $"{context.Naming.Short}共 {n} 行，前 {exact} 行与文件第 {context.Line(steps[0].File + 1)}-{matchedEnd} 行完全一致，"
                   + $"但最后 {off} 行文件里没有：{next}。"
                   + $"{context.Naming.Short}超出了实际文本——删掉或改正{pronoun}。";
        }

        if (firstOff == 0)
        {
            int matchedStart = context.Line(steps[lastOff + 1].File + 1);
            string before = context.Previous(steps[lastOff + 1].File) is { } prev
                ? $"第 {matchedStart} 行之前文件里是 '{Clamp(prev)}'"
                : "第 1 行就是文件开头";
            return $"{context.Naming.Short}共 {n} 行，后 {exact} 行与文件第 {matchedStart}-{context.Line(steps[^1].File + 1)} 行完全一致，"
                   + $"但开头 {off} 行文件里没有：{before}。"
                   + $"{context.Naming.Short}从实际文本之前就开始了——删掉或改正{pronoun}。";
        }

        return null;
    }

    private static string DescribeGaps(Alignment alignment, HintContext context)
    {
        var parts = new List<string>();
        if (alignment.Extra > 0) parts.Add($"多了 {alignment.Extra} 行文件里没有的（[extra]——删掉）");
        if (alignment.Missing > 0) parts.Add($"漏了 {alignment.Missing} 行文件里有的（[missing]——补回）");
        if (alignment.Diff > 0) parts.Add($"有 {alignment.Diff} 行内容不同（[diff]——照抄文件里的文本）");
        return $"{context.Naming.Short}{string.Join("；", parts)}。[ok] 行保持原样。";
    }

    /// <summary>
    /// 首空白差异的描述。尾空白已被 fuzzy 的 TrimEnd 吸收、走不到 NotFound，
    /// 这里能看到的空白差只剩行首（以及行首空格 vs 制表符）。
    /// </summary>
    private static string DescribeWhitespaceDiff(string expected, string found)
    {
        int expLeading = expected.Length - expected.TrimStart().Length;
        int fndLeading = found.Length - found.TrimStart().Length;

        return expLeading == fndLeading
            ? "——只差空白：一边是空格，一边是制表符。"
            : $"——只差空白：行首空白你写了 {expLeading} 个，文件里是 {fndLeading} 个。";
    }

    /// <summary>本地截断（不入依赖 ToolOutputTruncation.TruncateLine）：只为控制话术长度</summary>
    private static string Clamp(string s) => s.Length <= 120 ? s : s[..120] + " …[已截断]";

    #endregion

    /// <summary>
    /// Damerau-Levenshtein 编辑距离，上限 <paramref name="max"/> 即提前剪枝（返回 max+1）。
    /// 只需「够不够近」，不需要精确距离。
    /// </summary>
    private static int DamerauLevenshtein(string a, string b, int max = 60)
    {
        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > max) return max + 1;
        if (n == 0) return m;
        if (m == 0) return n;

        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        int[] prevPrev = new int[m + 1];
        for (int j = 0; j <= m; j++) { prev[j] = j; curr[j] = j; }

        for (int i = 1; i <= n; i++)
        {
            (prevPrev, prev, curr) = (prev, curr, prevPrev);
            curr[0] = i;
            int rowMin = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int val = Math.Min(prev[j] + 1, Math.Min(curr[j - 1] + 1, prev[j - 1] + cost));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    val = Math.Min(val, prevPrev[j - 2] + 1);
                }

                curr[j] = val;
                if (val < rowMin) rowMin = val;
            }

            if (rowMin > max) return max + 1;
        }

        return curr[m];
    }

    /// <summary>oldString 每行与文件行的对照结果</summary>
    private enum EStep
    {
        Exact,
        Whitespace,
        Diff,
        Extra, //oldString 有、文件里没有
        Missing, //文件里有、oldString 漏了
    }

    /// <param name="Kind">对照结果</param>
    /// <param name="Anchor">oldString 行下标；Missing 为 -1</param>
    /// <param name="File">文件行下标；Extra 为 -1</param>
    private readonly record struct Step(EStep Kind, int Anchor, int File);

    /// <summary>
    /// 话术里指代这段原文的说法：<see cref="Where"/> 是「谁没找到」，<see cref="Subject"/> 给「修正 …」，
    /// <see cref="Short"/> 用于短句与逐行对照的行号（英文结尾自带一个空格）
    /// </summary>
    private readonly record struct Naming(string Where, string Subject, string Short)
    {
        public string Wrote => $"{Short}写的是";

        public static Naming ForWhole(int index) =>
            new($"edits[{index}].oldString ", "oldString", "oldString ");

        /// <param name="segment">段号：1 开头一段；k ≥ 2 第 k 段</param>
        public static Naming ForSegment(int index, int segment) => segment == 1
            ? new($"edits[{index}].oldString 的开头一段", "oldString 的开头一段", "oldString ")
            : new($"edits[{index}] 的第 {segment} 段", $"oldString 的第 {segment} 段", $"第 {segment} 段");
    }

    /// <summary>候选表与话术共用的现场：文件名、指代、候选区相对文件头的行偏移（0 起算）、整份文件行</summary>
    private readonly record struct HintContext(string Label, Naming Naming, int Skip, string[] All)
    {
        /// <summary>候选区里的 1 起算行号换回文件行号</summary>
        public int Line(int line) => line + Skip;

        /// <summary>候选区某行（0 起算）之前的那一行；跨过搜索起点也能取到文件里真实的上一行</summary>
        public string? Previous(int index) => Skip + index > 0 ? All[Skip + index - 1] : null;
    }

    private sealed class Alignment(List<Step> steps)
    {
        public List<Step> Steps { get; } = steps;
        public int Diff { get; } = steps.Count(s => s.Kind == EStep.Diff);
        public int Extra { get; } = steps.Count(s => s.Kind == EStep.Extra);
        public int Missing { get; } = steps.Count(s => s.Kind == EStep.Missing);
        public int ContentMatched => Steps.Count(s => s.Kind is EStep.Exact or EStep.Whitespace);
        public bool HasGap => Extra + Missing > 0;

        /// <summary>对齐落在文件的哪一行（1 起算）</summary>
        public int StartLine => Steps.First(s => s.File >= 0).File + 1;

        /// <summary>解释不了的行数：改写、多出、缺失各算一行</summary>
        public int Unmatched => Diff + Extra + Missing;
    }
}
