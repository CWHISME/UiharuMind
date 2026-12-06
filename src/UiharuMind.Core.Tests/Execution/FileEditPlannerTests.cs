using System.Text;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.Core.Utils;

namespace UiharuMind.Core.Tests.Agent;

/// <summary>
/// 钉死编辑语义。这套语义是「模型改代码不改坏」的全部依靠：
/// 匹配必须唯一（不唯一就交回给模型加上下文，绝不替它猜一处）、重叠必须报错、
/// 失败必须整体不落盘、未命中的字节必须一个都不动。
///
/// 保守 fuzzy 的边界也在这里钉：吸收行尾空白与 CRLF/LF，<b>但绝不碰全角标点</b>——
/// 本仓注释通篇是带全角标点的中文，一次静默改写就是几十行无关变更（见 ADR 0007）。
/// </summary>
public class FileEditPlannerTests
{
    private static FileEditPlan Plan(string text, params (string Old, string New)[] edits)
        => FileEditPlanner.Plan(text, "x.cs",
            edits.Select(e => new FileEdit { OldString = e.Old, NewString = e.New }).ToList());

    private static string NewTextOf(FileEditPlan plan)
    {
        Assert.True(plan.Succeeded, plan.Error);
        // NewText 是 internal，测试项目通过 InternalsVisibleTo 看得见
        return plan.NewText;
    }

    [Fact]
    public void SingleEdit_ReplacesTheMatch()
    {
        FileEditPlan plan = Plan("a\nold\nc\n", ("old", "new"));

        Assert.Equal("a\nnew\nc\n", NewTextOf(plan));
    }

    [Fact]
    public void MultipleEdits_AllApplyInOneCall()
    {
        FileEditPlan plan = Plan("one\ntwo\nthree\n", ("one", "1"), ("three", "3"));

        Assert.Equal("1\ntwo\n3\n", NewTextOf(plan));
    }

    /// <summary>
    /// 每条 edit 都对着<b>原文</b>匹配，不是对着前几条的结果——
    /// 否则模型必须在脑子里模拟中间态，那是它最容易算错的一步
    /// </summary>
    [Fact]
    public void EveryEdit_MatchesAgainstTheOriginalText()
    {
        FileEditPlan plan = Plan("x = 1;\ny = 2;\n", ("x = 1;", "y = 9;"), ("y = 2;", "z = 8;"));

        Assert.Equal("y = 9;\nz = 8;\n", NewTextOf(plan));
    }

    [Fact]
    public void EmptyNewString_DeletesTheMatch()
    {
        FileEditPlan plan = Plan("a\nremove me\nc\n", ("remove me\n", ""));

        Assert.Equal("a\nc\n", NewTextOf(plan));
    }

    [Fact]
    public void AmbiguousOldString_FailsWithTheOccurrenceCount()
    {
        FileEditPlan plan = Plan("dup\ndup\n", ("dup", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("出现了 2 次", plan.Error);
        Assert.Contains("edits[0]", plan.Error);
    }

    /// <summary>找不到只跳过那一条，其余照写（ADR 0087）</summary>
    [Fact]
    public void MissingOldString_SkipsOnlyThatEntry()
    {
        FileEditPlan plan = Plan("a\nb\n", ("a", "A"), ("nowhere", "x"));

        Assert.True(plan.Succeeded);
        Assert.True(plan.IsPartial);
        Assert.Equal("A\nb\n", plan.NewText);
        Assert.Equal((1, 2), (plan.AppliedEdits, plan.TotalEdits));
        Assert.Equal([1], plan.SkippedIndexes);
        Assert.Contains("edits[1]", plan.SkippedNote);
        Assert.Contains("中没有找到", plan.SkippedNote);
    }

    /// <summary>全部匹配不上仍整批失败，每条都报出来，不只报第一条</summary>
    [Fact]
    public void AllEntriesMiss_FailsAndListsEveryOne()
    {
        FileEditPlan plan = Plan("a\nb\n", ("x", "1"), ("y", "2"));

        Assert.False(plan.Succeeded);
        Assert.Contains("edits[0]", plan.Error);
        Assert.Contains("edits[1]", plan.Error);
    }

    /// <summary>多处命中列出各处行号，且按写入后的新文本算：前面插了行，行号跟着挪</summary>
    [Fact]
    public void NotUnique_ListsLinesOfTheWrittenText()
    {
        FileEditPlan plan = Plan("head\ndup\ndup\n", ("head", "head\nnew1\nnew2"), ("dup", "x"));

        Assert.True(plan.IsPartial);
        Assert.Contains("出现了 2 次（起始于第 4、5 行）", plan.SkippedNote);
    }

    /// <summary>重叠归不到某一条，仍整批不写</summary>
    [Fact]
    public void Overlap_StillFailsTheWholeBatch_EvenWithAMiss()
    {
        FileEditPlan plan = Plan("abc\n", ("abc", "1"), ("bc", "2"), ("nowhere", "3"));

        Assert.False(plan.Succeeded);
        Assert.Contains("重叠", plan.Error);
    }

    // ---- NotFound 候选提示 ----

    /// <summary>
    /// oldString 找不到时,如果它跟文件里某一行足够像,话术里要带"第几行附近"的候选,
    /// 让模型一步修正而不是反复读抄
    /// </summary>
    [Fact]
    public void MissingOldString_GivesClosestLineHint()
    {
        FileEditPlan plan = Plan("public void Send()  \n{\n}\n", ("public void SendMsg()\n{", "public void SendMsg()\n{\n    Log();\n}"));

        Assert.False(plan.Succeeded);
        Assert.Contains("中没有找到", plan.Error);
        Assert.Contains("第 1 行", plan.Error);
        Assert.Contains("public void Send()", plan.Error);
    }

    /// <summary>
    /// oldString 与文件里任何一行都不够像时<b>不</b>给候选——避免把"没找到"误导向"第 N 行"
    /// 让模型以为差一点点,实际差了十万八千里
    /// </summary>
    [Fact]
    public void MissingOldString_FarFromEveryLine_NoHint()
    {
        FileEditPlan plan = Plan("a\n完全无关的一行\nc\n", ("zzzzz_qwerty_alpha\n{", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("中没有找到", plan.Error);
        // 无候选时绝不能给「具体第 N 行」的指向,也不能说「照下面最接近的匹配」——下面没有候选,那句引导是空头支票
        Assert.DoesNotContain("最接近的匹配：第", plan.Error);
        Assert.DoesNotContain("照下面「最接近的匹配」", plan.Error);
        // 没有落点时直说可能抄错文件，并引导 Read 确认，不再空指「提示位置附近」
        Assert.Contains("抄错了文件", plan.Error);
        Assert.Contains("`Read`", plan.Error);
    }

    /// <summary>
    /// 整块只差缩进是旧版最常翻车的场景:单行评分会指向远处一句内容相近的注释。
    /// 块级候选必须把内容同、空白差的行标成 [ws],并写清首空白数差。
    /// 整块统一差一层已由缩进偏移兜底接住,这里只让前两行差,走到失败话术。
    /// </summary>
    [Fact]
    public void MissingOldString_WhitespaceOnlyDiff_NamesLineAndWhitespace()
    {
        FileEditPlan plan = Plan(
            "/// <summary>搜索失败的种类</summary>\n"
            + "public enum ESearchFailureKind\n"
            + "{\n"
            + "    /// <summary>搜索根目录不存在</summary>\n"
            + "    DirectoryNotFound,\n",
            ("    /// <summary>搜索失败的种类</summary>\n    public enum ESearchFailureKind\n{\n"
             + "    /// <summary>搜索根目录不存在</summary>\n    DirectoryNotFound,", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（5/5 行内容一致）", plan.Error);
        Assert.Contains("[ws]", plan.Error);
        Assert.Contains("第 1 行：oldString 写的是", plan.Error);
        Assert.Contains("行首空白你写了 4 个，文件里是 0 个", plan.Error);
    }

    /// <summary>
    /// 块里第二行内容不同时,话术要指名是第几行,而不是只报一个笼统的"最近行"。
    /// </summary>
    [Fact]
    public void MissingOldString_SecondLineDiffers_NamesThatLine()
    {
        FileEditPlan plan = Plan("first\nsecond\nthird\n",
            ("first\nwrong\nthird", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（2/3 行内容一致）", plan.Error);
        Assert.Contains("第 2 行：oldString 写的是 \'wrong\'，文件里是 \'second\'", plan.Error);
        Assert.Contains("内容不同", plan.Error);
    }

    /// <summary>
    /// 尾随换行的 oldString（要连换行一起换）失败时也要给块级候选——
    /// 不能因为末尾空段直接放弃（镜像 LocateByLineWindow 的 consumesTerminator）。
    /// </summary>
    [Fact]
    public void MissingOldString_TrailingNewlineBlock_GivesBlockHint()
    {
        FileEditPlan plan = Plan("first\nsecond\nthird\n", ("first\nsecon\n", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（1/2 行内容一致）", plan.Error);
        Assert.Contains("第 2 行：oldString 写的是 \'secon\'，文件里是 \'second\'", plan.Error);
    }

    /// <summary>
    /// 连续 [ok] 行(≥2)折叠成摘要行,[diff] 逐行保留:模型自己刚发过 oldString,
    /// [ok] 原样返回是双倍浪费,差异行才是要改的地方
    /// </summary>
    [Fact]
    public void MissingOldString_OkRunsAreCollapsed()
    {
        FileEditPlan plan = Plan("1\n2\n3\n4\n5\n",
            ("1\n2\n3\nX\n5", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（4/5 行内容一致）", plan.Error);
        Assert.Contains("1-3 [ok]（3 行）", plan.Error);
        Assert.Contains("4 [diff] 4", plan.Error);
        Assert.Contains("oldString 第 4 行：X", plan.Error);
        Assert.DoesNotContain("2 [ok]", plan.Error);
        Assert.Contains("第 4 行：oldString 写的是 \'X\'，文件里是 \'4\'", plan.Error);
    }

    /// <summary>
    /// 实机：要删的方法块后面多带了一行文件里没有的 [Fact]（以为后面还有个测试）。
    /// 只报「line N: expected/found」时模型会对着重读的正文说服自己「明明一致」，得直说超出了实际文本，
    /// 并在差异行旁摆出 oldString 自己那行
    /// </summary>
    [Fact]
    public void MissingOldString_TrailingExtraLines_SaysOverrun()
    {
        const string method = "    [Fact]\n    public void Remove_DeletesPastedFile()\n    {\n"
                              + "        string dir = NewTestDir();\n        DeleteDir(dir);\n    }\n\n";
        FileEditPlan plan = Plan(method + "    private static string NewTestDir() =>\n        Path.Combine(x);\n",
            (method + "    [Fact]\n    public void Other()", ""));

        Assert.False(plan.Succeeded);
        Assert.Contains("1-7 [ok]（7 行）", plan.Error);
        Assert.Contains("8 [diff]     private static string NewTestDir() =>", plan.Error);
        Assert.Contains("oldString 第 8 行：    [Fact]", plan.Error);
        Assert.Contains("oldString 共 9 行，前 7 行与文件第 1-7 行完全一致", plan.Error);
        Assert.Contains("超出了实际文本", plan.Error);
    }

    /// <summary>头部多带的行同理，说的是「起点早于实际文本」</summary>
    [Fact]
    public void MissingOldString_LeadingExtraLine_SaysStartsBefore()
    {
        FileEditPlan plan = Plan("int unrelatedValue = 0;\nalpha();\nbeta();\ngamma();\n",
            ("// a comment that is not there\nalpha();\nbeta();\ngamma();", ""));

        Assert.False(plan.Succeeded);
        Assert.Contains("oldString 共 4 行，后 3 行与文件第 2-4 行完全一致", plan.Error);
        Assert.Contains("从实际文本之前就开始了", plan.Error);
    }

    /// <summary>末行只是错字不算多带：仍走逐行 expected/found</summary>
    [Fact]
    public void MissingOldString_TrailingTypo_NotOverrun()
    {
        FileEditPlan plan = Plan("first\nsecond line here\nthird\n", ("first\nsecond lien here", "x"));

        Assert.False(plan.Succeeded);
        Assert.DoesNotContain("超出了实际文本", plan.Error);
        Assert.Contains("第 2 行：oldString 写的是 \'second lien here\'，文件里是 \'second line here\'", plan.Error);
    }

    // 两个长得像的方法：中间多抄/漏抄一行时，等长窗口后半段错位，曾被另一个方法抢走
    private const string TwinMethods =
        "    [Fact]\n"
        + "    public void Remove_DeletesPastedFile()\n"
        + "    {\n"
        + "        string dir = NewTestDir();\n"
        + "        ImageDrawReferences references = new();\n"
        + "        string path = references.Items[0].Path;\n"
        + "        Assert.True(File.Exists(path));\n"
        + "        references.RemoveCommand.Execute(references.Items[0]);\n"
        + "        Assert.False(File.Exists(path));\n"
        + "        DeleteDir(dir);\n"
        + "    }\n"
        + "\n"
        + "    [Fact]\n"
        + "    public void Remove_KeepsDroppedFile()\n"
        + "    {\n"
        + "        string dir = NewTestDir();\n"
        + "        ImageDrawReferences references = new();\n"
        + "        string dropped = references.Items[0].Path;\n"
        + "        Assert.True(File.Exists(dropped));\n"
        + "        references.RemoveCommand.Execute(references.Items[0]);\n"
        + "        Assert.False(File.Exists(path));\n"
        + "        DeleteDir(dir);\n"
        + "    }\n";

    private static string FirstTwin(Func<string[], IEnumerable<string>> mutate) =>
        string.Join('\n', mutate(TwinMethods.Split('\n')[..11]));

    /// <summary>中间多抄了一行：标成 [extra]，位置还是第 1 行那个方法</summary>
    [Fact]
    public void MissingOldString_ExtraLineInTheMiddle_MarksExtra()
    {
        FileEditPlan plan = Plan(TwinMethods,
            (FirstTwin(l => l.Take(6).Append("        references.Refresh();").Concat(l.Skip(6))), "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（11/12 行内容一致）", plan.Error);
        Assert.Contains("1-6 [ok]（6 行）", plan.Error);
        Assert.Contains("[extra] oldString 第 7 行：        references.Refresh();", plan.Error);
        Assert.Contains("7-11 [ok]（5 行）", plan.Error);
        Assert.Contains("多了 1 行文件里没有的", plan.Error);
        Assert.DoesNotContain("超出了实际文本", plan.Error);
    }

    /// <summary>中间漏抄了一行：标成 [missing] 并给出文件里那行</summary>
    [Fact]
    public void MissingOldString_LineSkippedInTheMiddle_MarksMissing()
    {
        FileEditPlan plan = Plan(TwinMethods, (FirstTwin(l => l.Take(6).Concat(l.Skip(7))), "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（10/10 行内容一致）", plan.Error);
        Assert.Contains("7 [missing]         Assert.True(File.Exists(path));", plan.Error);
        Assert.Contains("漏了 1 行文件里有的", plan.Error);
    }

    /// <summary>中间一行改写、行数不变：仍走等长窗口，逐行 expected/found</summary>
    [Fact]
    public void MissingOldString_ChangedLineInTheMiddle_StaysLineByLine()
    {
        FileEditPlan plan = Plan(TwinMethods,
            (FirstTwin(l => l.Select((x, i) => i == 6 ? "        Assert.True(File.Exist(path));" : x)), "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 1 行（10/11 行内容一致）", plan.Error);
        Assert.Contains("7 [diff]         Assert.True(File.Exists(path));", plan.Error);
        Assert.Contains("第 7 行：oldString 写的是", plan.Error);
        Assert.DoesNotContain("[extra]", plan.Error);
    }

    [Fact]
    public void EmptyOldString_Fails()
    {
        FileEditPlan plan = Plan("a\n", ("", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("不能为空", plan.Error);
    }

    [Fact]
    public void OverlappingEdits_FailAndNameBothEntries()
    {
        FileEditPlan plan = Plan("abcdef\n", ("abcd", "X"), ("cdef", "Y"));

        Assert.False(plan.Succeeded);
        Assert.Contains("重叠", plan.Error);
        Assert.Contains("edits[0]", plan.Error);
        Assert.Contains("edits[1]", plan.Error);
    }

    [Fact]
    public void NoOpEdit_Fails()
    {
        FileEditPlan plan = Plan("same\n", ("same", "same"));

        Assert.False(plan.Succeeded);
        Assert.Contains("没有改动", plan.Error);
    }

    [Fact]
    public void NoEdits_Fails()
    {
        Assert.False(FileEditPlanner.Plan("a\n", "x.cs", []).Succeeded);
        Assert.False(FileEditPlanner.Plan("a\n", "x.cs", null).Succeeded);
    }

    // ---- 保守 fuzzy ----

    /// <summary>行尾多余空白不该让模型白跑一轮：它复制粘贴时经常把行尾空白吃掉或加上</summary>
    [Fact]
    public void TrailingWhitespaceDifference_IsAbsorbed()
    {
        FileEditPlan plan = Plan("void F()   \n{\n}\n", ("void F()\n{\n", "void G()\n{\n"));

        Assert.Equal("void G()\n{\n}\n", NewTextOf(plan));
    }

    /// <summary>模型把中文注释里的全角标点抄成半角（或反之）是常见错误，白名单归一要救回这类失败</summary>
    [Fact]
    public void FullWidthOldString_MatchesHalfWidthFileLine()
    {
        // 文件是半角注释，模型把 oldString 写成全角
        FileEditPlan plan = Plan("// 注意:这里会阻塞\nvoid Send()\n{\n}\n",
            ("// 注意：这里会阻塞\nvoid Send()\n{\n", "void Send()\n{\n    Log();\n"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("void Send()\n{\n    Log();\n}\n", NewTextOf(plan));
    }

    [Fact]
    public void HalfWidthOldString_MatchesFullWidthFileLine()
    {
        // 文件是全角注释，模型把 oldString 写成半角（更常见：模型从记忆里抄，中文注释偏好全角）
        FileEditPlan plan = Plan("// 注意：这里会阻塞\nvoid Send()\n{\n}\n",
            ("// 注意:这里会阻塞\nvoid Send()\n{\n", "void Send()\n{\n    Log();\n"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("void Send()\n{\n    Log();\n}\n", NewTextOf(plan));
    }

    /// <summary>
    /// 白名单边界：智能引号/破折号没有无语义冲突的半角对应，不归一。
    /// “→" 会把注释里的引号与代码字符串混为一谈，那一步不能存在。
    /// </summary>
    [Fact]
    public void QuotationMarks_AreNotNormalized()
    {
        FileEditPlan plan = Plan("// \"quoted\"\nx\n", ("// “quoted”\nx\n", "y\n"));

        Assert.False(plan.Succeeded);
        Assert.Contains("中没有找到", plan.Error);
    }

    [Fact]
    public void EmDash_IsNotNormalized()
    {
        FileEditPlan plan = Plan("// a -- b\nx\n", ("// a — b\nx\n", "y\n"));

        Assert.False(plan.Succeeded);
        Assert.Contains("中没有找到", plan.Error);
    }

    /// <summary>
    /// 文件同时存在全角与半角变体行时,归一会让两个窗口都命中——必须点破"差异只在标点",
    /// 否则模型以为真有俩一模一样的块、去加上下文永远加不对。
    /// 构造:文件里两处都是全角冒号,模型 oldString 抄成半角 → 精确 0 命中、归一两处命中。
    /// </summary>
    [Fact]
    public void FullWidthAmbiguity_NotUnique_NamesPunctuationAsTheDifference()
    {
        FileEditPlan plan = Plan(
            "// 注意：会阻塞\nvoid Send()\n{\n}\n// 注意：会阻塞\nvoid Send()\n{\n}\n",
            ("// 注意:会阻塞\nvoid Send()\n{\n", "x\n"));

        Assert.False(plan.Succeeded);
        Assert.Contains("出现了 2 次", plan.Error);
        Assert.Contains("只在全角/半角标点上不同", plan.Error);
    }

    /// <summary>普通的多处命中（无全角参与）保持原话术，不误导模型</summary>
    [Fact]
    public void PlainAmbiguity_NotUnique_KeepsOriginalMessage()
    {
        FileEditPlan plan = Plan("same\nsame\n", ("same", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("出现了 2 次", plan.Error);
        Assert.DoesNotContain("full-width", plan.Error);
    }

    /// <summary>模型一律按 \n 写，文件却可能是 CRLF。切行时两种终止符都不参与比较，差异结构性地被吸收</summary>
    [Fact]
    public void LfOldString_MatchesCrlfFile()
    {
        FileEditPlan plan = Plan("a\r\nold\r\nc\r\n", ("a\nold\n", "a\nnew\n"));

        Assert.Equal("a\r\nnew\r\nc\r\n", NewTextOf(plan));
    }

    /// <summary>新插入的行按文件的行尾风格写，不是按模型给的 \n</summary>
    [Fact]
    public void InsertedLines_TakeTheFilesLineEnding()
    {
        FileEditPlan plan = Plan("a\r\nb\r\n", ("b", "b1\nb2"));

        Assert.Equal("a\r\nb1\r\nb2\r\n", NewTextOf(plan));
    }

    /// <summary>
    /// pi 的 fuzzy 头一步是 NFKC，会把 （）：， 映射成 ASCII 半角。
    /// 本仓注释通篇中文全角标点，那一步必须不存在——这条测试就是那个决定的看门人
    /// </summary>
    [Fact]
    public void FullWidthPunctuation_IsNeverRewritten()
    {
        const string text = "// 和服务器通信（注意：这里会阻塞）\nvoid Send()  \n{\n}\n";

        FileEditPlan plan = Plan(text, ("void Send()\n{\n", "void Send()\n{\n    Log();\n"));

        string result = NewTextOf(plan);
        Assert.Contains("（注意：这里会阻塞）", result);
        Assert.DoesNotContain("(注意:", result);
    }

    /// <summary>混用换行的文件不该被统一：未命中的行连字节都不该动</summary>
    [Fact]
    public void MixedLineEndings_UntouchedLinesKeepTheirBytes()
    {
        FileEditPlan plan = Plan("crlf\r\nlf\ntarget\r\n", ("target", "hit"));

        Assert.Equal("crlf\r\nlf\nhit\r\n", NewTextOf(plan));
    }

    /// <summary>行内片段靠精确匹配，fuzzy 不该把"整行相等"放宽成"某行含有"</summary>
    [Fact]
    public void PartialLine_StillMatchesExactly()
    {
        FileEditPlan plan = Plan("int total = a + b;\n", ("a + b", "b + a"));

        Assert.Equal("int total = b + a;\n", NewTextOf(plan));
    }

    // ---- diff ----

    [Fact]
    public void Diff_CarriesLineNumbersAndContext()
    {
        FileEditPlan plan = Plan("l1\nl2\nl3\nold\nl5\nl6\n", ("old", "new"));

        Assert.True(plan.Succeeded, plan.Error);
        LineDiffEntry removed = Assert.Single(plan.Diff, x => x.Kind == ELineDiffKind.Removed);
        LineDiffEntry added = Assert.Single(plan.Diff, x => x.Kind == ELineDiffKind.Added);
        Assert.Equal(4, removed.LineNumber);
        Assert.Equal(4, added.LineNumber);
        Assert.Equal(3, plan.Diff.Count(x => x.Kind == ELineDiffKind.Context && x.LineNumber < 4)); //前置上下文
        Assert.Equal(2, plan.Diff.Count(x => x.Kind == ELineDiffKind.Context && x.LineNumber > 4)); //后置上下文(文件尾部只有 2 行)
    }

    /// <summary>
    /// 块头必须声明旧/新两套坐标，否则模型把 + 行（新坐标）和 - 行（旧坐标）当同一个坐标系，
    /// 拿行号去文件里找就找错地方。这是之前实机踩过的问题，这里钉死。
    /// </summary>
    [Fact]
    public void Diff_EmitsHunkHeader_DeclaringBothCoordinates()
    {
        // 单块：改 "old"（旧起行 1，旧 6 行）→ "new"（新起行 1，新 6 行）；上下文每侧 3 行
        FileEditPlan plan = Plan("l1\nl2\nl3\nold\nl5\nl6\n", ("old", "new"));

        Assert.True(plan.Succeeded, plan.Error);
        LineDiffEntry hunk = Assert.Single(plan.Diff, x => x.Kind == ELineDiffKind.Hunk);
        Assert.Equal("@@ -1,6 +1,6 @@", hunk.Text);

        // 渲染时 hunk 行整体输出，不带 + - 前缀或行号列
        string rendered = FileEditPlanner.RenderDiff(plan.Diff, 100);
        Assert.Contains("@@ -1,6 +1,6 @@", rendered);
        Assert.DoesNotContain("+ 2 2", rendered);
    }

    /// <summary>
    /// 多块时第二块的新起行必须带上前面块的行数偏移（delta），
    /// 否则模型以为第二块改动落在旧文件的同一位置，行号错位。
    /// </summary>
    [Fact]
    public void Diff_TwoHunks_SecondHeaderShiftsNewLineByDelta()
    {
        // 第一块把 1 行 "old1" 换成 2 行（旧起 1，旧 7 行；新 8 行）；
        // 第二块隔开 7 行（> 合并窗口 2×3），不合并：旧起 9，被前一块推后 1 行 → 新起 10。
        FileEditPlan plan = Plan("l1\nl2\nl3\nold1\nl5\nl6\nl7\nl8\nl9\nl10\nl11\nold2\nl13\n",
            ("old1", "new1\nnew1b"), ("old2", "x"));

        Assert.True(plan.Succeeded, plan.Error);
        string[] hunkTexts = plan.Diff.Where(x => x.Kind == ELineDiffKind.Hunk)
            .Select(x => x.Text).ToArray();
        Assert.Equal(["@@ -1,7 +1,8 @@", "@@ -9,5 +10,5 @@"], hunkTexts);
    }

    /// <summary>两处改动挨得近（间隔 ≤ ContextLines×2=2）时并成一块：中间的 b 各出现一次，而不是被两块的上下文各带一遍</summary>
    [Fact]
    public void Diff_MergesNearbyHunks()
    {
        FileEditPlan plan = Plan("a\nb\nc\nd\n", ("a", "A"), ("c", "C"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal([2, 4], //b 是块内上下文, d 是块尾上下文, 各一次不重复
            plan.Diff.Where(x => x.Kind == ELineDiffKind.Context).Select(x => x.LineNumber).ToArray());
    }

    /// <summary>
    /// 截断预算不够时,后一块<b>保留 hunk 头但内容放弃</b>——模型至少知道"这里还有一块"
    /// 及其坐标,不会拿到"有身无头"或"有头无身"。折叠提示带块数与 Read 指引。
    /// </summary>
    /// <summary>整文件被一个块删光时,新侧是 0 行,git 惯例是 <c>+0,0</c> 而不是 <c>+1,0</c></summary>
    [Fact]
    public void Diff_EntireFileDeleted_UsesZeroZeroForNewSide()
    {
        FileEditPlan plan = Plan("l1\nl2\nold\nl4\n", ("l1\nl2\nold\nl4\n", ""));

        Assert.True(plan.Succeeded, plan.Error);
        LineDiffEntry hunk = Assert.Single(plan.Diff, x => x.Kind == ELineDiffKind.Hunk);
        Assert.EndsWith(" +0,0 @@", hunk.Text);
    }

    /// <summary>
    /// 预算 5、两个 hunk：预算按 hunk 均分（第一块 2 行、第二块 3 行），各自给头尾骨架，
    /// 两个块的内容都有可见部分——不会出现「第一块吃光、第二块只剩空壳头」。
    /// </summary>
    [Fact]
    public void RenderDiff_Truncation_SplitsBudgetAcrossHunks_NeitherStarves()
    {
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,5 +1,5 @@"),
            new(ELineDiffKind.Context, "c1", 1),
            new(ELineDiffKind.Removed, "old", 2),
            new(ELineDiffKind.Added, "new", 2),
            new(ELineDiffKind.Hunk, "@@ -10,3 +10,3 @@"),
            new(ELineDiffKind.Context, "c2", 10),
            new(ELineDiffKind.Removed, "old2", 11),
            new(ELineDiffKind.Added, "new2", 11),
        ];

        // 预算 5:两块均分(2/2);必保行(红绿)超预算时给头尾骨架,折叠行也占预算
        string rendered = FileEditPlanner.RenderDiff(diff, 5);
        Assert.Contains("@@ -1,5 +1,5 @@", rendered);
        Assert.Contains("@@ -10,3 +10,3 @@", rendered);
        Assert.Contains("+ 2 new", rendered); //块 1 尾部红绿行可见
        Assert.Contains("+11 new2", rendered); //块 2 尾部红绿行可见
        Assert.DoesNotContain("- 2 old", rendered); //块 1 中部折叠
        Assert.DoesNotContain("-11 old2", rendered); //块 2 中部折叠
        Assert.DoesNotContain(" 1 c1", rendered); //context 全让位
        Assert.DoesNotContain(" 10 c2", rendered);
        Assert.Contains("另有 4 行差异未显示，涉及 2 个变更块", rendered); //两块都贡献了省略计数
    }

    /// <summary>
    /// 大块编辑里未变化的行被折叠后，真正的红绿行往往就放得进预算了——
    /// 折叠把「预算挤爆」的元凶从源头移除，而不是截断后补一句提示。
    /// c3-c8 六行未变化：尾部锚 c7/c8 保留，中部 c3-c6 折叠成一行摘要，old2/new2 全部可见。
    /// </summary>
    [Fact]
    public void RenderDiff_LargeHunk_UnchangedRunCollapsesAndChangesStayVisible()
    {
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,10 +1,10 @@"),
            new(ELineDiffKind.Context, "c1", 1),
            new(ELineDiffKind.Removed, "old2", 2),
            new(ELineDiffKind.Added, "new2", 2),
            new(ELineDiffKind.Context, "c3", 3),
            new(ELineDiffKind.Context, "c4", 4),
            new(ELineDiffKind.Context, "c5", 5),
            new(ELineDiffKind.Context, "c6", 6),
            new(ELineDiffKind.Context, "c7", 7),
            new(ELineDiffKind.Context, "c8", 8),
        ];

        // 预算 5:红绿行与折叠行优先,context 只补剩余预算(1 行)
        string rendered = FileEditPlanner.RenderDiff(diff, 5);
        Assert.Contains("@@ -1,10 +1,10 @@", rendered);
        Assert.Contains("old2", rendered); //红绿行优先保留
        Assert.Contains("new2", rendered);
        Assert.Contains("…（第 3-5 行，共 3 行未改动，与你的 oldString 相同）…", rendered); //尾部锚 3 行让位,中部折叠
        Assert.Contains(" 1 c1", rendered); //剩余预算补 1 行 context 锚
        Assert.DoesNotContain("c6", rendered); //context 锚超出预算被省略
        Assert.DoesNotContain("c5", rendered); //中部行只在折叠摘要里
        Assert.Contains("另有 3 行差异未显示", rendered); //省略 3 行 context
    }

    /// <summary>
    /// 真正改动的行本身（红绿行）超过预算时,折叠救不了,这时给头尾骨架:
    /// 头部 + 折叠行 + 尾部。尾部常常是改动真正的落点,只给头模型自纠能力打折。
    /// </summary>
    [Fact]
    public void RenderDiff_SingleHunk_HeadTailSkeleton_WhenChangesExceedBudget()
    {
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,20 +1,20 @@"),
            .. Enumerable.Range(1, 20).Select(i => new LineDiffEntry(ELineDiffKind.Added, $"line{i}", i)),
        ];

        // 预算 5:头 1 行 + 头尾各 2 行内容,中间 16 行折叠
        string rendered = FileEditPlanner.RenderDiff(diff, 5);
        Assert.Contains("@@ -1,20 +1,20 @@", rendered);
        Assert.Contains("line1", rendered); //头部可见
        Assert.Contains("line2", rendered);
        Assert.DoesNotContain("line10", rendered); //中部折叠
        Assert.Contains("line19", rendered); //尾部可见
        Assert.Contains("line20", rendered);
        Assert.Contains("…（省略 16 行）…", rendered); //hunk 内折叠行
        Assert.Contains("另有 16 行差异未显示，涉及 1 个变更块", rendered); //全局摘要
    }

    [Fact]
    public void RenderDiff_Truncation_WithoutHunks_FallsBackToLineTruncation()
    {
        // 无 hunk 头(非本工具产物):保持旧的逐行截断行为
        List<LineDiffEntry> diff = Enumerable.Range(1, 6)
            .Select(i => new LineDiffEntry(ELineDiffKind.Added, $"line{i}", i)).ToList();

        string rendered = FileEditPlanner.RenderDiff(diff, 3);
        Assert.Equal(4, rendered.Split('\n').Length); //3 行 + 折叠提示
        Assert.Contains("另有 3 行差异未显示", rendered);
    }

    [Fact]
    public void RenderDiff_CapsAndCountsTheRest()
    {
        List<LineDiffEntry> diff = Enumerable.Range(1, 10)
            .Select(i => new LineDiffEntry(ELineDiffKind.Added, $"line{i}", i)).ToList();

        string rendered = FileEditPlanner.RenderDiff(diff, 4);

        Assert.Equal(5, rendered.Split('\n').Length); //4 行 + 折叠提示
        Assert.Contains("另有 6 行差异未显示", rendered);
        Assert.StartsWith("+ 1 line1", rendered); //行号按最宽的那个右对齐
    }

    /// <summary>无 hunk 头的纯 context(非本工具产物)沿用旧的 &gt; 阈值折叠:4 行不折,5 行折</summary>
    [Fact]
    public void RenderDiff_NoHunk_ContextFallsBackToThresholdCollapse()
    {
        List<LineDiffEntry> diff4 = Enumerable.Range(1, 4)
            .Select(i => new LineDiffEntry(ELineDiffKind.Context, $"c{i}", i)).ToList();
        string rendered4 = FileEditPlanner.RenderDiff(diff4, 80);
        Assert.DoesNotContain("行未改动", rendered4);

        List<LineDiffEntry> diff5 = Enumerable.Range(1, 5)
            .Select(i => new LineDiffEntry(ELineDiffKind.Context, $"c{i}", i)).ToList();
        string rendered5 = FileEditPlanner.RenderDiff(diff5, 80);
        Assert.Contains("…（第 1-5 行，共 5 行未改动，与你的 oldString 相同）…", rendered5);
    }

    /// <summary>
    /// 用户实机场景：改 [a,b,c] 为 [x,b,c]（只改 1 行），修改下方是「内部相同 b,c + 尾部锚」。
    /// 规则：每个 hunk 头尾只保留 1 行锚定（ContextLines=1），内部不管多短都折叠成一行摘要。
    /// </summary>
    [Fact]
    public void RenderDiff_HunkKeepsOnlyAnchors_AndCollapsesInBetween()
    {
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,8 +1,8 @@"),
            new(ELineDiffKind.Context, "l1", 1),
            new(ELineDiffKind.Removed, "a", 3),
            new(ELineDiffKind.Added, "x", 3),
            new(ELineDiffKind.Context, "b", 4),
            new(ELineDiffKind.Context, "c", 5),
            new(ELineDiffKind.Context, "l6", 6),
            new(ELineDiffKind.Context, "l7", 7),
            new(ELineDiffKind.Context, "l8", 8),
        ];

        string rendered = FileEditPlanner.RenderDiff(diff, 80);

        Assert.Contains(" 1 l1", rendered); //头部锚保留
        Assert.Contains("-3 a", rendered); //红绿行原样
        Assert.Contains("+3 x", rendered);
        Assert.Contains("…（第 4-5 行，共 2 行未改动，与你的 oldString 相同）…", rendered); //内部相同行折叠
        Assert.Contains(" 6 l6", rendered); //尾部锚 3 行保留
        Assert.Contains(" 7 l7", rendered);
        Assert.Contains(" 8 l8", rendered);
        Assert.DoesNotContain(" 4 b", rendered); //内部行不再逐行出现
        Assert.DoesNotContain(" 5 c", rendered);
    }

    /// <summary>「只剩 1 行可折时不折」:游程长度 2(1 锚 + 1 内部)时折不掉 1 行,整体保留(省不了行数还丢原文)</summary>
    [Fact]
    public void RenderDiff_SingleCollapsibleLine_IsKeptWhole()
    {
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,4 +1,4 @@"),
            new(ELineDiffKind.Context, "c1", 1),
            new(ELineDiffKind.Context, "c2", 2),
            new(ELineDiffKind.Removed, "old", 3),
            new(ELineDiffKind.Added, "new", 3),
        ];

        string rendered = FileEditPlanner.RenderDiff(diff, 80);

        Assert.Contains(" 1 c1", rendered);
        Assert.Contains(" 2 c2", rendered); //1 行可折时不折,整体保留
        Assert.DoesNotContain("行未改动", rendered);
    }

    /// <summary>
    /// 单行截断:minified JSON 之类一行可达几十 KB,行数上限拦不住——必须按字符截。
    /// 截断加 …[truncated] 与 Read/Grep 同款口吻,行号列不受影响。
    /// </summary>
    [Fact]
    public void RenderDiff_OverlongLine_IsTruncatedPerLine()
    {
        string longText = new string('x', 300);
        List<LineDiffEntry> diff =
        [
            new(ELineDiffKind.Hunk, "@@ -1,1 +1,1 @@"),
            new(ELineDiffKind.Removed, longText, 1),
            new(ELineDiffKind.Added, "short", 1),
        ];

        string rendered = FileEditPlanner.RenderDiff(diff, 80);

        Assert.Contains("-1 " + new string('x', 240) + " …[已截断]", rendered); //行号列宽 1,无填充
        Assert.Contains("+1 short", rendered);
        Assert.DoesNotContain(new string('x', 241), rendered); //超 240 的部分不进上下文
    }

    // ---- 落盘保真 ----

    [Fact]
    public async Task Bom_SurvivesAnEdit_AndIsNeverAddedToFilesWithoutIt()
    {
        string dir = Directory.CreateTempSubdirectory("uiharu-bom-").FullName;
        try
        {
            string withBom = Path.Combine(dir, "bom.cs");
            string withoutBom = Path.Combine(dir, "plain.cs");
            await File.WriteAllTextAsync(withBom, "old\n", new UTF8Encoding(true), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(withoutBom, "old\n", new UTF8Encoding(false), TestContext.Current.CancellationToken);

            foreach (string path in new[] { withBom, withoutBom })
            {
                FileEditPlan plan = await FileEditPlanner.PlanFileAsync(path, "f.cs",
                    [new FileEdit { OldString = "old", NewString = "new" }], TestContext.Current.CancellationToken);
                Assert.True(plan.Succeeded, plan.Error);
                await File.WriteAllBytesAsync(path, plan.Envelope.ToBytes(plan.NewText), TestContext.Current.CancellationToken);
            }

            Assert.Equal([0xEF, 0xBB, 0xBF], (await File.ReadAllBytesAsync(withBom, TestContext.Current.CancellationToken))[..3]);
            Assert.Equal("new\n", await File.ReadAllTextAsync(withBom, TestContext.Current.CancellationToken));
            Assert.Equal("new\n"u8.ToArray(), await File.ReadAllBytesAsync(withoutBom, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MissingFile_FailsWithTheLabelTheModelUsed()
    {
        FileEditPlan plan = await FileEditPlanner.PlanFileAsync(
            Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}.cs"), "src/Nope.cs",
            [new FileEdit { OldString = "a", NewString = "b" }], TestContext.Current.CancellationToken);

        Assert.False(plan.Succeeded);
        Assert.Contains("找不到文件 'src/Nope.cs'", plan.Error);
    }


    #region 省略记号（ADR 0088）

    private const string T = EditElision.Token;

    [Fact]
    public void Elision_OwnLine_ReplacesFromHeadToTail()
    {
        FileEditPlan plan = Plan("a\nstart\nm1\nm2\nend\nz\n", ($"start\n{T}\nend", "X"));

        Assert.Equal("a\nX\nz\n", NewTextOf(plan));
        Assert.Equal("edits[0] 的省略部分：第 3–4 行（2 行）。", plan.ElisionNote);
    }

    [Fact]
    public void Elision_TailTakesTheNearestAfterHead()
    {
        FileEditPlan plan = Plan("begin\nx\nend\ny\nend\n", ($"begin\n{T}\nend", "B"));

        Assert.Equal("B\ny\nend\n", NewTextOf(plan));
    }

    [Fact]
    public void Elision_TokenInNewString_KeepsTheElidedText()
    {
        FileEditPlan plan = Plan("head();\nmid1\nmid2\nfoot();\n",
            ($"head();\n{T}\nfoot();", $"try {{\n\t{T}\n}} // foot"));

        Assert.Equal("try {\nmid1\nmid2\n} // foot\n", NewTextOf(plan));
    }

    [Fact]
    public void Elision_Inline_MatchesWithinALine()
    {
        FileEditPlan plan = Plan("你好呀，我的世界\n", ($"你好{T}界", "Hi"));

        Assert.Equal("Hi\n", NewTextOf(plan));
        Assert.Equal("edits[0] 的省略部分：第 1 行内 5 个字符。", plan.ElisionNote);
    }

    [Fact]
    public void Elision_HeadNotUnique_IsRejected()
    {
        FileEditPlan plan = Plan("dup\na\nend\ndup\nb\n", ($"dup\n{T}\nend", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("开头一段在 'x.cs' 中出现了 2 次（起始于第 1、4 行）", plan.Error);
    }

    [Fact]
    public void Elision_PunctuationOnlyTail_IsRejected()
    {
        FileEditPlan plan = Plan("void F()\n{\n\tA();\n}\n", ($"void F()\n{T}\n}}", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("只有括号或标点", plan.Error);
    }

    [Fact]
    public void Elision_LiteralTokenInFile_MatchesAsText()
    {
        FileEditPlan plan = Plan($"a {T} b\n", ($"a {T} b", $"c {T} d"));

        Assert.Equal($"c {T} d\n", NewTextOf(plan));
        Assert.Null(plan.ElisionNote);
    }

    [Fact]
    public void Elision_TokenOnlyInNewString_IsLiteral()
    {
        FileEditPlan plan = Plan("a\n", ("a", $"用 {T} 连接首尾"));

        Assert.Equal($"用 {T} 连接首尾\n", NewTextOf(plan));
    }

    [Fact]
    public void Elision_TokenCountMismatch_IsSkipped()
    {
        FileEditPlan plan = Plan("h1\nm\nf1\nother\n",
            ($"h1\n{T}\nf1", $"{T}\n{T}"), ("other", "OTHER"));

        Assert.True(plan.IsPartial);
        Assert.Equal("h1\nm\nf1\nOTHER\n", NewTextOf(plan));
        Assert.Contains("newString 里却有 2 处", plan.SkippedNote);
    }

    [Fact]
    public void Elision_CrlfFile_KeepsElidedBytes()
    {
        FileEditPlan plan = Plan("s\r\nm\r\ne\r\n", ($"s\n{T}\ne", $"S\n{T}\nE"));

        Assert.Equal("S\r\nm\r\nE\r\n", NewTextOf(plan));
    }

    [Fact]
    public void Elision_TailMissing_ReportsTheSegment()
    {
        FileEditPlan plan = Plan("begin\nx\n", ($"begin\n{T}\nfinish", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 段（在前一段之后找）没有找到", plan.Error);
    }

    /// <summary>段内失败的行号必须按段标注：写成「oldString 第 1 行」会把模型引去改开头一段</summary>
    [Fact]
    public void Elision_TailMissing_NamesLinesBySegment()
    {
        FileEditPlan plan = Plan("begin\nx\nfinish2\n", ($"begin\n{T}\nfinish", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 段第 1 行：finish", plan.Error);
        Assert.DoesNotContain("oldString 第 1 行", plan.Error);
        // 头段命中在哪、这一段从哪行往后找，两项都得报：否则分不清是段内容写错还是头段锚错
        Assert.Contains("开头一段唯一命中第 1 行", plan.Error);
        Assert.Contains("只从第 2 行往后找", plan.Error);
    }

    /// <summary>这一段原文其实在搜索起点之前：说破它在第几行，而不是猜「开头一段锚错了」</summary>
    [Fact]
    public void Elision_TailMissing_OriginalBeforeSearchStart_SaysWhereItIs()
    {
        FileEditPlan plan = Plan("void A()\n{\nint64 Uploaded = 0;\n}\n\nbegin\nx\n",
            ($"begin\n{T}\nint64 Uploaded = 0;", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 段原文就在第 3 行", plan.Error);
        Assert.Contains("检查两段顺序", plan.Error);
        // 开头一段是唯一命中的硬约束，「让它只命中一处」这句照做也不会改变任何东西
        Assert.DoesNotContain("只命中一处", plan.Error);
    }

    /// <summary>行内模式是逐字符比对，失败时要说明怎么换成逐行宽容口径</summary>
    [Fact]
    public void Elision_InlineTailMissing_TellsHowToGetLineMode()
    {
        FileEditPlan plan = Plan("abc\ndef\n", ($"abc{T}xzz", "Q"));

        Assert.False(plan.Succeeded);
        Assert.Contains("单独占一行", plan.Error);
        Assert.Contains("若各段本身就是完整的行", plan.Error);
    }

    /// <summary>段内多行时三句描述都得说「第 2 段」，不能退回整串的「你的 oldString」</summary>
    [Fact]
    public void Elision_SegmentOverrun_SaysTheSegmentNotTheWholeOldString()
    {
        FileEditPlan plan = Plan("begin\nline A\nline B\nline C\n",
            ($"begin\n{T}\nline A\nline B\nline C\nline F", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 段共 4 行", plan.Error);
        Assert.DoesNotContain("你的 oldString", plan.Error);
        // 候选就在搜索域内，不该冒出「原文在搜索起点之前」
        Assert.DoesNotContain("原文就在", plan.Error);
        Assert.DoesNotContain("EditMissHintResult", plan.Error);
    }

    [Fact]
    public void Elision_SegmentGap_SaysTheSegment()
    {
        FileEditPlan plan = Plan("begin\nint A = 0;\nint B = 1;\nint C = 2;\n",
            ($"begin\n{T}\nint A = 0;\nint X = 9;\nint Y = 8;\nint B = 1;\nint C = 2;", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 段多了 2 行文件里没有的", plan.Error);
        Assert.DoesNotContain("你的 oldString", plan.Error);
    }

    /// <summary>开头一段失败时主语是「oldString 的开头一段」，不是让模型去重写整条</summary>
    [Fact]
    public void Elision_HeadMissing_NamesTheHeadSegment()
    {
        FileEditPlan plan = Plan("a\nb\n", ($"zzz\n{T}\nfinish", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("开头一段没有找到", plan.Error);
        Assert.Contains("oldString 的开头一段", plan.Error);
        Assert.DoesNotContain("修正 oldString；", plan.Error);
    }

    /// <summary>开头一段已经到文件末尾：不能说「从第 lines+1 行往后找」</summary>
    [Fact]
    public void Elision_TailMissing_HeadAtEof_SaysNothingLeft()
    {
        FileEditPlan plan = Plan("begin\n", ($"begin\n{T}\nfinish", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("不可能在开头一段之后找到", plan.Error);
        Assert.Contains("后面没有内容可找", plan.Error);
        Assert.DoesNotContain("只从第 2 行往后找", plan.Error);
    }

    /// <summary>开头一段在末尾但段原文就在上面：要说出行号，不是只叫模型去换开头一段</summary>
    [Fact]
    public void Elision_TailMissing_HeadAtEof_SaysWhereTheOriginalIs()
    {
        FileEditPlan plan = Plan("int64 Meter;\nbegin\n", ($"begin\n{T}\nint64 Meter;", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("原文就在第 1 行", plan.Error);
        Assert.Contains("开头一段已经是文件末尾", plan.Error);
    }

    /// <summary>空文件不该被当成「开头一段已经是文件末尾（第 0 行）」：那是段内专用的分支</summary>
    [Fact]
    public void EmptyFile_OrdinaryEdit_StaysAnOrdinaryMiss()
    {
        FileEditPlan plan = Plan("", ("zzz", "y"));

        Assert.False(plan.Succeeded);
        Assert.Contains("中没有找到", plan.Error);
        Assert.DoesNotContain("第 0 行", plan.Error);
        Assert.DoesNotContain("开头一段", plan.Error);
    }

    /// <summary>超行数的段给不出候选表，但「原文就在上方」这条线索也要给</summary>
    [Fact]
    public void Elision_HugeSegment_StillReportsTheOriginalAbove()
    {
        string body = string.Join('\n', Enumerable.Range(1, 45).Select(i => $"line {i}"));
        FileEditPlan plan = Plan($"head\n{body}\nbegin\nx\n", ($"begin\n{T}\n{body}", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("原文就在第 2 行", plan.Error);
    }

    /// <summary>
    /// 段内 overrun 的头侧：匹配从候选区首行开始时，上一行往往在被裁掉的搜索域里，
    /// 不能说成「第 1 行就是文件开头」
    /// </summary>
    [Fact]
    public void Elision_SegmentOverrun_HeadSide_ReadsTheLineAboveTheSearchStart()
    {
        FileEditPlan plan = Plan("begin\nline A\nline B\n", ($"begin\n{T}\nXX\nline A\nline B", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("第 2 行之前文件里是 'begin'", plan.Error);
        Assert.DoesNotContain("第 1 行就是文件开头", plan.Error);
    }

    /// <summary>域内已有像样的候选时，搜索起点之前那处只能当附注，不能抢主结论</summary>
    [Fact]
    public void Elision_TailMissing_BeforeSearchIsOnlyANote_WhenTheDomainHasACandidate()
    {
        FileEditPlan plan = Plan("int64 MeterUploadedBytesThisWindow = 0;\nbegin\nx\nint64 MeterUploadedBytesThisWindow = 1;\n",
            ($"begin\n{T}\nint64 MeterUploadedBytesThisWindow = 0;", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("最接近的匹配：第 4 行", plan.Error);
        Assert.Contains("另外，第 2 段原文也在第 1 行", plan.Error);
    }

    /// <summary>记号写在行尾时段自带前导换行：行内比较要按「行里含有」，不能把空行当段首行</summary>
    [Fact]
    public void Elision_InlineSegmentWithLeadingNewline_StillFindsItBeforeTheHead()
    {
        FileEditPlan plan = Plan("int64 Meter = 0;\nbegin\nx\n", ($"begin{T}\nint64 Meter", "X"));

        Assert.False(plan.Succeeded);
        Assert.Contains("原文就在第 1 行", plan.Error);
    }

    // ---- 单行前缀：以某串开头的整行 ----

    [Fact]
    public void Elision_LinePrefix_ReplacesTheWholeLine()
    {
        FileEditPlan plan = Plan("a\nfoo bar\nc\n", ($"foo{T}", "FOO"));

        Assert.Equal("a\nFOO\nc\n", NewTextOf(plan));
    }

    /// <summary>newString 里的记号保留该行行尾，只改行首</summary>
    [Fact]
    public void Elision_LinePrefix_TokenInNewString_KeepsTheLineTail()
    {
        FileEditPlan plan = Plan("a\nfoo bar;\nc\n", ($"foo{T}", $"FOO{T}"));

        Assert.Equal("a\nFOO bar;\nc\n", NewTextOf(plan));
    }

    [Fact]
    public void Elision_LinePrefix_NotUnique_IsRejected()
    {
        FileEditPlan plan = Plan("foo1\nfoo2\n", ($"foo{T}", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("以「foo」开头的整行", plan.Error);
        Assert.Contains("有 2 处", plan.Error);
    }

    [Fact]
    public void Elision_LinePrefix_NoLineStartsWith_IsRejected()
    {
        FileEditPlan plan = Plan("bar\n", ($"foo{T}", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("以「foo」开头的整行", plan.Error);
        Assert.Contains("没有这样的行", plan.Error);
    }

    /// <summary>原文优先：文件里真有这串字符时按字面命中，不当前缀处理</summary>
    [Fact]
    public void Elision_LinePrefix_LiteralTokenInFile_MatchesAsText()
    {
        FileEditPlan plan = Plan($"a {T} b\n", ($"a {T} b", "z"));

        Assert.Equal("z\n", NewTextOf(plan));
        Assert.Null(plan.ElisionNote);
    }

    [Fact]
    public void Elision_LinePrefix_EmptyPrefix_IsRejected()
    {
        FileEditPlan plan = Plan("anything\n", (T, "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("之前没有原文", plan.Error);
    }

    #endregion

    #region 省略记号变体（ADR 0088）

    /// <summary>模型把跨行记号写成 Unicode 范围写法时照样认，不必等它自己猜对</summary>
    [Fact]
    public void Elision_UnicodeRangeVariant_IsAccepted()
    {
        string variant = "[" + '\u0000' + "-" + '\uffff' + "]*?";
        FileEditPlan plan = Plan("head\nvoid A()\n{\n}\nvoid B()\n{\n}\ntail\n",
            ("void A()" + variant + "void B()", "merged"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("head\nmerged\n{\n}\ntail\n", NewTextOf(plan));
        Assert.NotNull(plan.ElisionNote);
    }

    /// <summary>漏了非贪婪 ? 的写法也按同一记号处理</summary>
    [Fact]
    public void Elision_UnicodeRangeWithoutQuestionMark_IsAccepted()
    {
        string variant = "[" + '\u0000' + "-" + '\uffff' + "]*";
        FileEditPlan plan = Plan("head\nvoid A()\n{\n}\nvoid B()\n{\n}\ntail\n",
            ("void A()" + variant + "void B()", "merged"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("head\nmerged\n{\n}\ntail\n", NewTextOf(plan));
    }

    #endregion

    #region 单行缩进兜底

    /// <summary>整段内容全对、只有一行多带一个制表符：按文件对齐命中，newString 原样写（它本来就是对的）</summary>
    [Fact]
    public void SingleLineIndent_ExtraTab_IsRescued_WithoutShiftingNewString()
    {
        FileEditPlan plan = Plan("a\n\t\t\"GameToolkit\",  // 日志\nc\n",
            ("a\n\t\t\t\"GameToolkit\",  // 日志\nc", "a\n\t\t\"GameToolkit\",  // new\nc"));

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("a\n\t\t\"GameToolkit\",  // new\nc\n", NewTextOf(plan));
        Assert.NotNull(plan.SingleIndentNote);
        Assert.Contains("第 2 行", plan.SingleIndentNote);
        Assert.Equal(EIndentShift.None, plan.IndentShift); //不能当成整段偏移
        // 这里一个字符都没剥，不能对模型说「已去掉行号前缀」——那会和 SingleIndentNote 自相矛盾
        Assert.False(plan.StrippedLinePrefixes);
    }

    /// <summary>文件比 oldString 多一个制表符：模型多半连 newString 也少抄了，按原样写会静默改坏缩进，不兜</summary>
    [Fact]
    public void SingleLineIndent_MissingTab_IsRejected()
    {
        FileEditPlan plan = Plan("a\n\t\tvalue();\nc\n", ("a\n\tvalue();\nc", "a\n\t\tvalue2();\nc"));

        Assert.False(plan.Succeeded);
        Assert.Contains("没有找到", plan.Error);
    }

    /// <summary>两处相似块、只有一处差一个 tab：修正后仍不唯一，不替模型挑</summary>
    [Fact]
    public void SingleLineIndent_Ambiguous_IsRejected()
    {
        // 两处都满足「第一行多一个 tab、第二行全等」：修正后两处都能命中，必须报歧义而不是挑一处。
        string text = "\tone();\n\ttwo();\nX\n\tone();\n\ttwo();\n";
        FileEditPlan plan = Plan(text, ("\t\tone();\n\ttwo();", "changed"));

        Assert.False(plan.Succeeded);
    }

    /// <summary>内容本身不同：不能靠缩进兜底吞掉真正的抄错</summary>
    [Fact]
    public void SingleLineIndent_ContentDiff_IsRejected()
    {
        FileEditPlan plan = Plan("head\n\t\tfoo();\ntail\n", ("head\n\t\t\tfooo();\ntail", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("没有找到", plan.Error);
    }

    /// <summary>多行里只有一行差两个制表符：不是「多带一个 Read 前缀」，不兜</summary>
    [Fact]
    public void SingleLineIndent_TwoTabs_IsRejected()
    {
        FileEditPlan plan = Plan("head\n\tfoo();\nend\n", ("head\n\t\t\tfoo();\nend", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("没有找到", plan.Error);
    }

    #endregion

    #region 失败回执给落点

    /// <summary>没有整块候选时也要给 Read 落点：报文件规模与片段命中的行，不再是空话「提示位置附近」</summary>
    [Fact]
    public void MissingOldString_WithoutCandidate_GivesProbeLines()
    {
        FileEditPlan plan = Plan("head\npublic void SendMsg() { Log(); }\ntail\n",
            ("public void SendMsg()\n{ totally unrelated lines here\n}", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("文件共 3 行", plan.Error);
        Assert.Contains("第 2 行", plan.Error);
        Assert.Contains("请 `Read`", plan.Error);
        Assert.DoesNotContain("最接近的匹配：第", plan.Error);
    }

    /// <summary>片段在文件里一处都没有时别硬指路，直说可能抄错文件</summary>
    [Fact]
    public void MissingOldString_NoProbeHits_SaysWrongFile()
    {
        FileEditPlan plan = Plan("a\n完全无关的一行\nc\n", ("zzzzz_qwerty_alpha\n{", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("一处都没有", plan.Error);
        Assert.Contains("抄错了文件", plan.Error);
    }

    /// <summary>重叠回执给出合并样例，别只说「合并成一条」让模型原样重发</summary>
    [Fact]
    public void Overlap_ShowsConcreteMergePlan()
    {
        FileEditPlan plan = Plan("abcdef\n", ("abcd", "X"), ("cdef", "Y"));

        Assert.False(plan.Succeeded);
        Assert.Contains("重叠的是 'cd'", plan.Error);
        Assert.Contains("合并成一条再发", plan.Error);
        Assert.Contains("oldString 写第 1 行起的整段原文", plan.Error);
        Assert.Contains("newString 写两条合在一起的结果", plan.Error);
    }

    /// <summary>一条完全包住另一条：不能把两条 newString 首尾相接，那是错示范</summary>
    [Fact]
    public void Overlap_Nested_DoesNotSuggestConcatenatingNewStrings()
    {
        FileEditPlan plan = Plan("abcdefgh\n", ("abcdef", "X"), ("cdef", "Y"));

        Assert.False(plan.Succeeded);
        Assert.Contains("一条包住另一条", plan.Error);
        Assert.DoesNotContain("newString 写两条合在一起的结果", plan.Error);
        Assert.Contains("不要把两条的 newString 首尾相接", plan.Error);
    }

    /// <summary>两条从同一处开始：首尾相接会把原文写两遍，不给这个样例</summary>
    [Fact]
    public void Overlap_SameStart_IsTreatedAsNested()
    {
        FileEditPlan plan = Plan("abcdef\n", ("abc", "X"), ("abcdef", "Y"));

        Assert.False(plan.Succeeded);
        Assert.Contains("同一处开始", plan.Error);
        Assert.DoesNotContain("newString 写两条合在一起的结果", plan.Error);
    }

    /// <summary>oldString 全是短行/空行：直说没法定位，别误报「抄错了文件」</summary>
    [Fact]
    public void MissingOldString_AllShortLines_SaysCannotLocate()
    {
        FileEditPlan plan = Plan("a\nbb\nccc\n", ("a\nzz", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("每行都太短", plan.Error);
        Assert.DoesNotContain("抄错了文件", plan.Error);
    }

    /// <summary>字面片段不中、但单行差一个词时给近似行：「少个 const」是最常见的抄错</summary>
    [Fact]
    public void MissingOldString_ApproximateProbe_FindsSimilarLine()
    {
        FileEditPlan plan = Plan("head\nconst int Value = 1;\ntail\n",
            ("conts int Value = 1;\nnext line that never exists here", "x"));

        Assert.False(plan.Succeeded);
        Assert.Contains("有相近的行", plan.Error);
        Assert.Contains("第 2 行", plan.Error);
    }

    #endregion
}
