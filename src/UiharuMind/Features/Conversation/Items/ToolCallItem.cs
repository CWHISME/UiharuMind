/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Generic;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Generated;
using UiharuMind.Shared.Controls;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Windows;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 工具卡：结果与参数的截断视图、失败原因说人话、Edit 的 diff、子会话入口。入口：ResultText / ShowFullResult
/// </summary>
/// <summary>
/// 工具调用卡片:按工具类别渲染(shell / 文件 / 技能 / MCP / 通用)
/// </summary>
public partial class ToolCallItem : ConversationItemBase
{
    private ToolResultView _resultView = ToolResultTruncation.Empty; //结果纯文本的截断视图
    private ToolResultView _argumentsView = ToolResultTruncation.Empty; //参数原文的截断视图(同一套阈值)

    /// <inheritdoc />
    public override bool IsHeightStable => !IsRunning && !IsAwaitingReport && !_resultImages.IsLoading;

    public string CallId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;

    /// <summary>卡片图标(SVG 图标名，按工具类别)</summary>
    public string IconName { get; init; } = "wrench";

    /// <summary>
    /// 本次委派建出来的<b>子会话</b>标识；空串即普通工具调用，卡片上不出现入口。
    ///
    /// 两条来路，都指向同一个 id：跑着的时候由 <c>SubSessionStartedContent</c> 现场交过来，
    /// 回放历史时从工具结果末尾的 <c>[sub-session: …]</c> 认出来。
    /// 过程本身不在这里——它是子会话自己的历史，点开即读（见 ADR 0021）。
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSubSession))]
    private string _subSessionId = string.Empty;

    /// <summary>这张卡片是不是一次子代理委派</summary>
    public bool HasSubSession => SubSessionId.Length > 0;

    /// <summary>
    /// 工具结果里那行子会话标识（回放时据此恢复入口）。只认末行：Read 等普通工具读到的正文里
    /// 也可能出现这串字样，不锚定会让普通卡片误挂「查看过程」。不按工具名过滤是因为委派工具改过几次名
    /// </summary>
    private static readonly Regex _subSessionMarker = new(@"\[sub-session:\s*([A-Za-z0-9]+)\]\s*\z",
        RegexOptions.Compiled);

    /// <summary>
    /// 从工具结果里认出子会话标识。回放历史时走这条——那时 <c>SubSessionStartedContent</c>
    /// 早已随当时那一轮消失，而结果文本是落了盘的。
    /// 结果里的是前 8 位短号（<see cref="SubSessionIdAlias.Short"/>），这里反查回真实 ID 才能开窗。
    /// 只认唯一命中：查不到（会话已删，或普通工具读到的正文恰好以这行收尾）点了也打不开，
    /// 撞号则可能开错窗，两种都不挂入口。
    /// </summary>
    /// <param name="resultText">工具结果正文</param>
    /// <returns>真实子会话标识；没有、查不到或撞号则为空串</returns>
    public static string ParseSubSessionId(string? resultText)
    {
        if (string.IsNullOrEmpty(resultText)) return string.Empty;
        Match match = _subSessionMarker.Match(resultText);
        if (!match.Success) return string.Empty;
        // 卡片不知道自己属于哪个父会话,只能全局按子会话反查
        IReadOnlyList<ChatSessionMeta> runs = SubSessionIdAlias.Match(null, match.Groups[1].Value);
        return runs.Count == 1 ? runs[0].SessionId : string.Empty;
    }

    [ObservableProperty] private string _argumentSummary = string.Empty;
    [ObservableProperty] private string _argumentsJson = string.Empty;

    /// <summary>本次调用涉及的文件路径（没有则为空）。只用来给全文窗按扩展名挑语法高亮</summary>
    [ObservableProperty] private string _filePath = string.Empty;

    /// <summary>调用参数里的 offset（没有为 1）。Read 的全文窗据此让行号对上原文件</summary>
    public int ReadOffset { get; init; } = 1;
    [ObservableProperty] private bool _isRunning = true;
    [ObservableProperty] private bool _isSuccess = true;

    /// <summary>
    /// <b>已派出 / 结果待回</b>：这次委派转入后台跑着，工具调用本身早就返回了。
    ///
    /// 光看调用有没有结果不够——委派默认后台执行之后，卡片在派出后一秒内就拿到结果，
    /// 于是显示成「成功」，而子代理还要跑好几分钟（实测中位数 3 分钟）。
    /// 这一档 ADR 0021 就预付过（「不要设计成三态」），ADR 0025 把它用起来。
    /// </summary>
    [ObservableProperty] private bool _isAwaitingReport;
    [ObservableProperty] private string _resultText = string.Empty;
    [ObservableProperty] private bool _isExpanded;

    /// <summary>
    /// 结果区语法高亮的语言来源。<b>结果形态由工具语义决定，不靠文案前缀猜</b>：
    /// 只有「结果=文件正文」的工具（目前 <see cref="FileToolNames.Read"/>，白名单式）才按 FilePath
    /// 扩展名上色；回执类（Write）与非正文类一律纯文本。白名单方向安全——新工具忘了声明就纯文本，
    /// 不会重现「同一回执随扩展名忽有忽无像 bug」。失败结果不是正文，也不上色；
    /// Edit 走独立 diff 面板（<see cref="ResultDiffLines"/>），不参与本判定
    /// </summary>
    public string? ResultHighlightSource
    {
        get
        {
            string path = FilePath;
            // Read 看图的结果是预览路径不是正文，按图片扩展名上色只会得到一片乱色
            return IsFileContentTool(ToolName) && IsSuccess && !string.IsNullOrEmpty(path)
                   && !ImagePreview.IsImagePath(path)
                ? path
                : null;
        }
    }

    /// <summary>
    /// 「结果=文件正文」的工具名白名单。加新正文型工具时在这里补一行；
    /// 回执型工具（Write 等）天然不在此列，无需登记
    /// </summary>
    internal static bool IsFileContentTool(string toolName) => toolName == FileToolNames.Read;

    /// <summary>
    /// 结果面板真正渲染的正文。<see cref="ResultText"/> 是原文，绑到控件上的<b>只有</b>这一小段。
    ///
    /// 曾经有过一个「就地展开全文」的开关，它是错的：会话流没有虚拟化，
    /// 把几十万字换进 <c>SelectableTextBlock</c> 等于当场冻住界面。全文现在一律去
    /// <see cref="TextFileWindow.ShowText"/>（文本窗的只读查看），那边的内核按行虚拟化。
    /// </summary>
    public string ResultDisplayText => _resultView.DisplayText;

    /// <summary>结果原文是否超过阈值（决定截断提示行的显隐；↗ 入口与它无关，常驻）</summary>
    public bool IsResultTruncated => _resultView.IsTruncated;

    /// <summary>结果的截断提示行文案</summary>
    public string ResultTruncationHint => ToolResultTruncation.FormatTruncationHint(_resultView);

    /// <summary>
    /// 失败原因的中文解释（派生自结果正文，不另存状态，重放、重启都在）。
    /// 只解释「调用根本没跑」的三种：唤醒轮无窗口没弹审批、审批无人回应、被框架拒绝；
    /// 英文原文照旧显示（证据），这一行说人话。拒绝不细分原因——非用户拒绝的措辞细分只会误标，
    /// 原文已如实写明。成功的结果永远返回空串——正文恰好撞上标记文本的文件照常显示，不误报。
    /// </summary>
    public string ResultFailureHint
    {
        get
        {
            if (IsSuccess) return string.Empty;
            if (ToolCallCancellation.IsWakeUnanswered(ResultText))
                return Loc.Text(LangKey.ToolResultWakeUnansweredHint);
            if (ToolCallCancellation.IsApprovalUnanswered(ResultText))
                return Loc.Text(LangKey.ToolResultUnansweredHint);
            if (ToolCallCancellation.IsRejection(ResultText))
                return Loc.Text(LangKey.ToolResultRejectedHint);
            return string.Empty;
        }
    }

    /// <summary>参数面板真正渲染的正文。参数原文此前<b>零截断</b>——一次 Write 带几百 KB 就直接进排版</summary>
    public string ArgumentsDisplayText => _argumentsView.DisplayText;

    /// <summary>参数原文是否超过阈值</summary>
    public bool IsArgumentsTruncated => _argumentsView.IsTruncated;

    /// <summary>参数的截断提示行文案（与结果共用一套文案，口径一致）</summary>
    public string ArgumentsTruncationHint => ToolResultTruncation.FormatTruncationHint(_argumentsView);

    /// <summary>
    /// 结果正文里的 diff 行（目前只有 <c>Edit</c> 会有）。空集合表示按纯文本渲染结果。
    /// 编辑成功后的 diff 在审批卡片上有增删配色，在这张卡片上曾经是一片灰字——
    /// 同一份 diff 两种观感，而这张卡片才是自动放行档位下唯一看得到改动的地方。
    /// </summary>
    public IReadOnlyList<DiffLineView> ResultDiffLines { get; private set; } = [];

    /// <summary>是否有 diff 可展示（有则替换掉纯文本结果面板）</summary>
    public bool HasResultDiff => ResultDiffLines.Count > 0;

    partial void OnResultTextChanged(string value)
    {
        ResultDiffLines = DiffLineView.ParseToolResult(value, ToolName);
        // diff 那一支不用截断:Core 侧 PermissiveFileAccessTools.MaxEditDiffLines 已把它封死在 80 行,
        // 到不了阈值。截断只管纯文本那支
        // Read 正文每行带行号前缀是给模型的，卡片里剥掉显示
        _resultView = HasResultDiff ? ToolResultTruncation.Empty
            : ToolResultTruncation.Build(IsFileContentTool(ToolName) ? ReadLineNumbers.Strip(value).Text : value);
        OnPropertyChanged(nameof(ResultDiffLines));
        OnPropertyChanged(nameof(HasResultDiff));
        OnPropertyChanged(nameof(ResultDisplayText));
        OnPropertyChanged(nameof(IsResultTruncated));
        OnPropertyChanged(nameof(ResultTruncationHint));
        OnPropertyChanged(nameof(ResultFailureHint));
        OnPropertyChanged(nameof(ResultHighlightSource));
    }

    partial void OnIsSuccessChanged(bool value)
    {
        OnPropertyChanged(nameof(ResultFailureHint));
        OnPropertyChanged(nameof(ResultHighlightSource));
    }

    partial void OnArgumentsJsonChanged(string value)
    {
        _argumentsView = ToolResultTruncation.Build(value);
        OnPropertyChanged(nameof(ArgumentsDisplayText));
        OnPropertyChanged(nameof(IsArgumentsTruncated));
        OnPropertyChanged(nameof(ArgumentsTruncationHint));
    }

    /// <summary>把结果原文交给文本窗只读查看（非模态、可多开，与卡片各看各的）</summary>
    [RelayCommand]
    private void ShowFullResult()
    {
        // 语言来源与卡片同口径：回执（已保存/已修改 开头）不是文件正文，不上色；
        // 其余才是文件正文，按 FilePath 扩展名高亮，Read 读的是 Markdown 就直接进预览
        // Read 正文的行号前缀剥掉，改由文本窗的行号栏显示：从前缀读出原文件行号，
        // 末尾的截断附注与大纲不带前缀，不是原文，不编号
        if (IsFileContentTool(ToolName) && IsSuccess)
        {
            ReadContent content = ReadLineNumbers.Strip(ResultText);
            // 加前缀之前存下的旧会话没有前缀，照旧按调用的 offset 与截断附注推算
            LineNumbering numbering = content.ContentLines > 0
                ? new LineNumbering(content.FirstLine, content.ContentLines)
                : new LineNumbering(ReadTruncationNote.FirstLineOf(ReadOffset, ResultText),
                    ReadTruncationNote.ContentLineCount(ResultText));
            TextFileWindow.ShowText($"{ToolName} · {Loc.Text(LangKey.ToolFullTextResult)}", content.Text,
                ResultHighlightSource, numbering: numbering);
            return;
        }

        TextFileWindow.ShowText($"{ToolName} · {Loc.Text(LangKey.ToolFullTextResult)}", ResultText,
            ResultHighlightSource, numbering: LineNumbering.Whole);
    }

    /// <summary>把参数原文交给文本窗只读查看</summary>
    [RelayCommand]
    private void ShowFullArguments()
    {
        // 与结果同一个口径:语言只由"这次调用涉及哪个文件"决定,不按工具名也不按参数名分支——
        // Write 的正文在参数里(content),Read 的正文在结果里,新工具放哪都不用改这里。
        // 开头那几行"filePath: …"在任何语法下都只是普通标识符,不上色但也不会乱。
        // 参数是「键: 值」清单不是文档,即使涉及 Markdown 文件也不默认预览(要看渲染手动切)
        TextFileWindow.ShowText($"{ToolName} · {Loc.Text(LangKey.ToolFullTextArguments)}", ArgumentsJson,
            FilePath, preview: false);
    }

    /// <summary>
    /// 打开这次委派的子会话。与右栏「子代理」面板点进去<b>是同一个动作</b>——
    /// 一个窗口、一个视图、一份 ViewModel，跑着还是跑完了由它自己判（外驱模式）
    /// </summary>
    [RelayCommand]
    private void ShowActivity()
    {
        if (SubSessionId.Length == 0) return;
        SubSessionWindowOpener.Open(SubSessionId);
    }
}
