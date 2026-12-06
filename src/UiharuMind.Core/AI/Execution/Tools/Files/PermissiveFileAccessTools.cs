/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution.Harness;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.Core.Utils;

namespace UiharuMind.Core.AI.Execution.Files;

// [MFA绕坑] 绕:框架 FileAccessProvider 拒绝一切绝对路径 因:该类 internal 无法继承修改 删除条件:框架允许配置路径策略
/// 五个工具:Read / Write / Edit / Glob / Grep。
/// Glob 采用 Meziantou.Framework.Globbing 实现递归路径枚举;Grep 采用 Glacier.Grep 高性能检索引擎
/// (它自带 .gitignore/.ignore/.rgignore 的层级排除,对齐 ripgrep 行为)。
/// 读(编码探测/分流看图/附注)全在 <see cref="FileReader"/>,编辑语义(唯一匹配/重叠检测/保守 fuzzy/落盘保真)
/// 全在 <see cref="FileEditPlanner"/>,Grep 结果整形在 <see cref="GrepResultShaper"/>;
/// 本类只负责工具面、写入与落盘;Write 覆盖前经 <see cref="IFileBackupStore"/> 自动备份。
/// 写工具各包一层 ApprovalRequiredAIFunction,沿用 MFA 的审批管线。
internal sealed class PermissiveFileAccessTools
{
    // —— 输出限幅:工具输出直接进模型上下文,编码会话的上下文大头是工具结果而非对话。
    //    Read 的限幅在 FileReader;Grep 的在 GrepResultShaper;Glob 超过 MaxGlobEntries 换目录统计(见
    //    RenderDirectorySummary);shell 由框架截断。——

    /// <summary>Glob 内联列出的条目上限（一条约 15 token），超了换目录统计；Read 列目录也用它做条目总上限</summary>
    internal const int MaxGlobEntries = 150;

    /// <summary>Edit 回给模型的 diff 行数上限（与审批卡片共用，见 <c>FileEditPlanner.DefaultMaxDiffLines</c>）</summary>
    internal const int MaxEditDiffLines = FileEditPlanner.DefaultMaxDiffLines;

    /// <summary>Edit diff 单行长度上限（minified JSON 一行可达几十 KB，行数上限拦不住）</summary>
    internal const int MaxEditDiffLineChars = FileEditPlanner.DefaultMaxDiffLineChars;

    // 描述只写契约;Read 与 Shell 的分工归命令行纪律段(AgentToolPrompts.BuildShell)
    // 目录那条不点 Glob 的名:脑(ADR 0082)不挂 Glob,而描述是各处共用的
    private const string ReadDescription =
        "读取文件的内容；传目录则列出该目录下的文件与目录（只列这一层）。可通过传递 whole 参数读全文，outline 读大纲，大文件先看结构，再按行号只读需要的段。注意每行前的「行号+制表符」是参照，不是文件内容。";

    private const string ReadImagesDescription =
        " 也可以直接用于读取/查看图片。多张图片可用分号（;）拼接在一个 filePath 里（如 \"a.png;b.png\"）一次附加多张，"
        + "拼接里的每一项都必须是图片路径；路径本身含分号的单个文件仍按完整路径读，不受影响。"; //只有视觉模型的装配才说

    private const string SearchPathDescription = //Glob 与 Grep 的 path 参数共用
        "可选，省略则搜索整个工作目录。需要缩小搜索范围时传一个子目录或单个文件。";

    /// <summary>
    /// 同文件的"读→计划→写"互斥锁。<c>AllowConcurrentInvocation=true</c> 时同一轮的两个 Edit/Write
    /// 打同一文件会静默 lost-update；锁表进程级静态，主代理与子代理的实例天然互斥。
    ///
    /// 用定长 striped 数组而不是字典：内存有界，碰撞的代价只是偶发伪串行。key 大小写不敏感
    /// （macOS/Windows 默认文件系统如此）。父目录是符号链接的别名路径会拿到不同条纹，
    /// 与 ApprovalModeMapper"不解析符号链接"的口径一致，接受（见 <see cref="ResolveWriteTarget"/>）。
    /// </summary>
    private const int FileLockStripes = 64;

    private static readonly SemaphoreSlim[] _fileLocks = BuildFileLocks();

    private static SemaphoreSlim[] BuildFileLocks()
    {
        SemaphoreSlim[] locks = new SemaphoreSlim[FileLockStripes];
        for (int i = 0; i < locks.Length; i++) locks[i] = new SemaphoreSlim(1, 1);
        return locks;
    }

    private static SemaphoreSlim LockFor(string path)
        => _fileLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) % _fileLocks.Length];

    private readonly AgentPathResolver _paths;
    private readonly FileReader _reader;
    private readonly SimpleGlobber _glob;
    private readonly SimpleGrepper _grepper;
    private readonly IFileBackupStore _backupStore; //组合持有:Write 覆盖前备份用,可注入
    private readonly EReadImageMode _imageMode; //决定 Read 的描述提不提图片

    public PermissiveFileAccessTools(string workspaceRoot, IFileBackupStore? backupStore = null)
        : this(new AgentPathResolver(workspaceRoot), backupStore)
    {
    }

    /// <summary>
    /// 构造文件工具集
    /// </summary>
    /// <param name="paths">路径口径</param>
    /// <param name="backupStore">Write 覆盖前的备份；null 用默认目录</param>
    /// <param name="imageMode">Read 读到图片时怎么办，由装配按模型与识图开关定</param>
    /// <param name="offerSummary">Read 截断时是否提示可交给 Summary，由装配按它是否挂载定</param>
    /// <param name="attachedImageVisible">图片是否已随本轮用户消息附在眼前，见 <see cref="TurnAttachedImages"/></param>
    public PermissiveFileAccessTools(AgentPathResolver paths, IFileBackupStore? backupStore = null,
        EReadImageMode imageMode = EReadImageMode.None, bool offerSummary = false,
        Func<byte[], bool>? attachedImageVisible = null)
    {
        _paths = paths;
        _reader = new FileReader(paths, imageMode, ImagePreview.Downscaler, offerSummary, attachedImageVisible);
        _glob = new SimpleGlobber(paths);
        _grepper = new SimpleGrepper(paths);
        _backupStore = backupStore ?? new FileBackupStore();
        _imageMode = imageMode;
        Directory.CreateDirectory(paths.WorkspaceRoot);
    }

    public IReadOnlyList<AITool> Create(bool disableWriteTools = false)
    {
        var tools = new List<AITool>
        {
            ToolJson.CreateFunction(Read, FileToolNames.Read,
                _imageMode == EReadImageMode.Attach ? ReadDescription + ReadImagesDescription : ReadDescription),
            ToolJson.CreateFunction(Glob, FileToolNames.Glob),
            ToolJson.CreateFunction(Grep, FileToolNames.Grep),
        };

        if (!disableWriteTools)
        {
            tools.Add(Wrap(ToolJson.CreateFunction(Write, FileToolNames.Write)));
            tools.Add(Wrap(ToolJson.CreateFunction(Edit, FileToolNames.Edit)));
        }

        return tools;

        static AITool Wrap(AIFunction function) => new ApprovalRequiredAIFunction(function);
    }

    [Description("按 glob 模式查找文件，如 “**/*.c”。搜文件内容用 Grep")]
    internal async Task<string> Glob(
        [Description("匹配模式")] string pattern,
        [Description("可选，工作目录的相对路径(也接受非工作目录的绝对路径)")]
        string? path = null,
        CancellationToken ct = default)
    {
        GlobOutcome outcome = await _glob
            .SearchAsync(pattern, path, MaxGlobEntries, collectStats: true, ct: ct)
            .ConfigureAwait(false);

        if (outcome.Failure != null)
        {
            return SearchFailureRenderer.Render(outcome.Failure, FileToolNames.Grep);
        }

        // 过宽时不罗列半截路径列表，换按目录聚合的统计：
        // 模型一眼看出命中集中在哪几个目录，再决定收窄方向，而不是扫读半截列表
        if (outcome.Truncated)
        {
            return RenderDirectorySummary(outcome);
        }

        return ToolResultText.Compose(BuildGlobNotice(outcome), RenderEntries(outcome.Entries));
    }

    /// <summary>
    /// 条目正文:文件在前、目录在后(文件才是下一步 Read/Edit 的对象;按纯字典序两者会逐行交替,很难扫),
    /// 目录用末尾 "/" 标识(模型最熟的约定),不再给每行加 [FILE]/[DIR] 前缀;
    /// 文件都标大小:纪律段要它别把大文件整个拉进来,这是判断依据(一条约 4 token,误读一次大文件是上万 token)。
    /// 只标超阈值的不行——没标注就分不清"小"和"没测"。刻意按路径而不按修改时间排:同目录的文件挨在一起,
    /// 模型扫得出结构。排序只在这一层做,界面那侧有自己的习惯(见 SearchService)。
    /// Glob 与 Read 列目录共用这一份,免得两处漂移。
    /// </summary>
    private static string RenderEntries(IReadOnlyList<GlobEntry> entries) =>
        string.Join('\n', entries
            .OrderBy(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Path, StringComparer.Ordinal)
            .Select(entry => entry.IsDirectory
                ? $"{entry.Path}/"
                : $"{entry.Path} ({GameUtils.FormatBytes(entry.SizeBytes)})"));

    /// <summary>
    /// 命中过宽时渲染目录聚合统计（与 Grep 命中地图同思路，共用 <see cref="PathGrouping"/>）：
    /// 不返半截列表——半截按扫描序/字典序取，无相关度排序，模型会锚定到运气好的前缀上；
    /// 目录分布按全量命中统计（SimpleGlobber 一直数到统计上限），聚合到 ≤50 组，
    /// 模型据此判断搜宽没搜宽、该往哪个目录收窄，比罗列路径省下上千 token。
    /// 第一行就声明「这不是文件列表」：小模型容易从第一行就照着做。
    /// 注意：触顶（TotalHitsCapped）时分组也只覆盖前 statsCap 条命中，分布同样是下限——
    /// 别把「分组总和 = 总数」当不变量。5000 条分布足够模型判断方向，这是有意的取舍。
    /// internal 供测试直接验证横幅语义（触顶时 "N+" 而不是假精确的 "N"）。
    /// </summary>
    internal static string RenderDirectorySummary(GlobOutcome outcome)
    {
        List<PathGrouping.PathGroup> groups = PathGrouping.Group(
            outcome.HitPaths.Select(path => (path, 1)).ToList());

        string countText = outcome.TotalHitsCapped
            ? $"共 {outcome.TotalHits}+ 条命中"
            : $"共 {outcome.TotalHits} 条命中";
        string notice = $"{countText}，范围太宽，下面是按目录的分布，不是文件列表。";
        string body = string.Join('\n', groups.Select(group => $"{group.Prefix}: {group.Total} 条"));
        string guidance = $"已按目录聚合为 {groups.Count} 组。"
                          + PathGrouping.DescribeLabels(groups)
                          + $"{ToolResultText.NarrowGuidance}。";
        return ToolResultText.Compose(notice, body, guidance);
    }

    private static string? BuildGlobNotice(GlobOutcome outcome)
    {
        if (outcome.Entries.Count == 0)
        {
            return $"已搜索 \"{outcome.ResolvedDirectory}\" —— 0 条命中；"
                   + "路径存在，只是没有匹配。";
        }

        // 未截断、有命中：条目本身就是全部事实，一行一条，行数即总数，
        // 不再拼一句冗余的「共 N 条命中」让模型为分隔行与说明多付 token。
        // 与 Grep 刻意不同：Grep 一条命中带上下文行，行数≠命中数，所以它保留
        // 「共 N 行命中」；Glob 一行一条，数行就知道总数。
        return null;
    }

    // 命中过多时怎么办只由地图的 Notice 说:它就贴在触发那一刻,描述里再写一遍是每轮白付
    [Description("搜索文件内存在的指定内容。代码文件的命中前会标出所在结构，如 [位于 12–40] void Run()，可直接按这个范围 Read")]
    internal async Task<string> Grep(
        [Description("匹配模式（ripgrep 语法）")] string pattern,
        [Description("可选，每处命中前后显示多少行上下文。")] int contextLines = 0,
        // 编译不过的正则会自动按字面串重搜并在 Notice 里说明,事前不必叮嘱
        [Description("可选，将匹配模式作为正则表达式处理")] bool isRegex = true,
        [Description("可选，区分大小写。默认不区分；精确匹配标识符时传 true")]
        bool caseSensitive = false,
        // 带路径或 **/ 前缀的 glob 在搜索器里已剥成裸文件名,不必再警告模型别这么写
        [Description("可选，按文件名的 glob 过滤，如 [\"*.cs\"]。只匹配文件名，与 path 同时生效")]
        string[]? fileGlobs = null,
        [Description("可选，工作目录的相对路径(也接受非工作目录的绝对路径)，需要缩小搜索范围时传指定目录或单个文件路径。不传则搜整个工作目录")]
        string? path = null,
        [Description("可选，只列出命中的文件（命中数与行号），不返回匹配内容。只想知道哪些文件提到了它时用")]
        bool filesOnly = false,
        CancellationToken ct = default)
    {
        // 上限 8：上下文按命中数放大（1 万命中 × 16 行 × 行长），不 clamp 仍能撑爆内存
        int effectiveContext = filesOnly ? 0 : Math.Clamp(contextLines, 0, 8);
        GrepOutcome outcome = await _grepper
            .SearchAsync(pattern, isRegex, caseSensitive, effectiveContext, maxDepth: null, fileGlobs, path,
                ct)
            .ConfigureAwait(false);
        return GrepResultShaper.Shape(outcome, pattern, filesOnly,
            file => _paths.TryResolve(file, out string full, out _) ? FileOutline.ExtractFile(full) : null,
            effectiveContext);
    }

    // 生效的是 CreateFunction 传进去的 ReadDescription（覆盖这里）；这里只为本地阅读，
    // 改契约请改常量，只改这行不会出现在模型的 schema 里
    [Description("读取指定文件；传目录则列出其中的文件与目录")]
    internal async Task<string> Read(
        [Description("文件路径，工作目录的相对路径(也接受其它目录的绝对路径)。传目录则列出其中的文件与目录。")]
        string filePath,
        [Description("起始行号，1 起算。负数从末尾计：-100 读最后 100 行")]
        int offset = 1,
        [Description("从 offset 开始，最多返回的行数，须为正数")]
        int? limit = null,
        [Description("可选，一次读完全文，不受单次返回的字节上限限制。")]
        bool whole = false,
        [Description("可选，只返回文件大纲。")] bool outline = false,
        CancellationToken cancellationToken = default)
    {
        // 目录 = 列直接子项，工具侧直接枚举这一层：脑（ADR 0082）只挂 Read/Grep，这是它唯一的目录入口
        if (TryGetListableDirectory(filePath, out string full))
        {
            string listing = ListDirectory(full, cancellationToken);
            return offset != 1 || limit != null || whole || outline
                ? $"{listing}\noffset/limit/whole/outline 是读文件的参数，列目录时已忽略。"
                : listing;
        }

        if (limit <= 0 && !whole) return $"limit 须为正数（所传 {limit}）；读末尾几行用负的 offset，读全文传 whole=true。";

        return whole
            ? await _reader.ReadAsync(filePath, 1, FileReader.WholeFile, outline, cancellationToken).ConfigureAwait(false)
            : await _reader.ReadAsync(filePath, offset, limit, outline, cancellationToken).ConfigureAwait(false);
    }

    /// 记忆目录本身读的是索引而不是列表，交回 <see cref="FileReader"/>
    private bool TryGetListableDirectory(string filePath, out string full)
    {
        full = string.Empty;
        return _paths.TryResolve(filePath, out full, out _)
            && _paths.RelativeToMemory(full) != "."
            && Directory.Exists(full);
    }

    /// <summary>
    /// 列目录：直接枚举一层子项，不套 Glob 的排除口径（硬排除/ignore/点目录规则）——
    /// “列出这一层有什么”是直述，不是搜索；继承搜索排除反而误导：`Read "bin"` 会诡异地为空。
    /// 枚举核心与文件浏览器的浏览态共用 <see cref="DirectoryLister"/>，这里只做映射与裁剪。
    ///
    /// 额度交给 <see cref="DirectoryLister.ListDirectoriesFirst"/>：目录先占、文件用剩下的。
    /// 不预留的话，目录名排在文件后面就会被一路挤掉（实测 160 个文件 + 一个 zdir，
    /// 按枚举序取前 150 条里 0 个目录）——而 Read 是脑（ADR 0082）唯一的目录入口，
    /// 看不见子目录就无路可走。条目总量仍是 <see cref="MaxGlobEntries"/>，token 预算不涨。
    /// </summary>
    /// <param name="full">已解析的目录绝对路径</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>工具结果</returns>
    private string ListDirectory(string full, CancellationToken ct)
    {
        string shown = _paths.ToPortable(full); // 回显用相对工作区的写法，与列表条目同形态
        DirectoryFirstListing listing;
        try
        {
            listing = DirectoryLister.ListDirectoriesFirst(full, MaxGlobEntries, ct);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return $"无法枚举目录 \"{shown}\"：{e.Message}";
        }

        List<GlobEntry> entries = listing.Directories.Concat(listing.Files)
            .Select(entry => new GlobEntry(_paths.ToPortable(entry.FullPath), entry.IsDirectory, entry.SizeBytes))
            .ToList();

        if (entries.Count == 0)
        {
            return $"目录 \"{shown}\" 是空的，里面没有条目。";
        }

        // 先声明这是目录列表再给条目：裸列表长这样会和小文件正文撞形，弱模型会把路径行当内容读
        string head = $"目录 \"{shown}\" 的直接子项（文件在前带大小，目录带 /）：";
        return ToolResultText.Compose(head, RenderEntries(entries), BuildTruncationNotice(listing, MaxGlobEntries));
    }

    /// <summary>
    /// 额度怎么分的如实报账：只报放不下的事，没看过的一类不说话。
    /// 「额度不够」与「根本没有」是两回事：前者要说，后者说了就是骗模型去找不存在的东西。
    /// </summary>
    /// <param name="listing">目录优先的收集结果</param>
    /// <param name="maxItems">本次的条目总上限（文案里的数字都从它来，别硬编码常量）</param>
    /// <returns>收窄建议；没有截断时 null</returns>
    private static string? BuildTruncationNotice(DirectoryFirstListing listing, int maxItems)
    {
        List<string> parts = new();
        if (listing.HasMoreDirectories) parts.Add($"子目录超过 {maxItems} 个，只列了前 {maxItems} 个");

        if (listing.HasMoreFiles)
        {
            parts.Add(listing.Directories.Count >= maxItems
                ? "条目额度已被子目录占满，文件未列出"
                // 没子目录就别提子目录：那会描出一个根本不存在的层
                : listing.Directories.Count > 0
                    ? $"文件只给出 {listing.Files.Count} 个（条目额度优先留给了子目录）"
                    : $"文件只给出 {listing.Files.Count} 个");
        }

        if (parts.Count == 0) return null;
        return string.Join("；", parts) + "。要看更深处，Read 列表中列出的子目录；要找特定文件，用 Grep 按内容定位。";
    }

    [Description("新建文件，或整份替换已有文件")]
    internal async Task<string> Write(
        [Description("文件路径，工作目录的相对路径(也接受非工作目录的绝对路径)")]
        string filePath,
        [Description("完整的文件内容")] string content,
        CancellationToken ct = default)
    {
        if (!_paths.TryResolve(filePath, out string resolved, out string pathError)) return $"[写入失败] {pathError}";
        // 写目标解析 symlink:锁与落盘都对着真实路径(否则链接被替换成普通文件)
        string full = ResolveWriteTarget(resolved);
        SemaphoreSlim fileLock = LockFor(full);
        await fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[]? originalBytes = null; //已有文件才有,顺手读来做备份与信封
            if (File.Exists(full)) originalBytes = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);

            // 覆盖已有文件时沿用它的编码、BOM 与行尾风格;新建文件则是无 BOM 的 UTF-8 + 模型给的 \n。
            // 不这么做的话,让模型重写一个 CRLF 或 GBK 文件会顺手把整份文件的行尾或编码改掉
            TextFileEnvelope envelope = originalBytes is null
                ? TextFileEnvelope.FromText(string.Empty)
                : TextFileEnvelope.FromBytes(originalBytes);
            string body = envelope.ConvertNewLines(content);

            // 原编码写不下新内容(Big5、Shift-JIS、单字节编码才会)就改存 UTF-8 并说出来:
            // 整份替换的意图是明确的,不像 Edit 那样只改一小段却把整个文件换了编码
            string encodingNote = string.Empty;
            if (!envelope.CanEncode(body))
            {
                encodingNote = $"已改存为 UTF-8：{envelope.EncodingName} 存不下部分新字符。";
                envelope = envelope.ToUtf8();
            }

            string? backupPath = null; //新建文件无备份
            if (originalBytes is not null)
                backupPath = await _backupStore.BackupAsync(full, originalBytes, ct).ConfigureAwait(false);

            await SaveAsync(full, envelope, body, ct).ConfigureAwait(false);
            int lines = content.Split('\n').Length;
            string backupNote = backupPath is null ? string.Empty : $"原版本已备份到 '{backupPath}'。";
            return $"{FileToolNames.WriteSucceededPrefix}{filePath}'（{lines} 行）。{encodingNote}{backupNote}" +
                   MemoryListLine(full, body);
        }
        finally
        {
            fileLock.Release();
        }
    }

    [Description($"""
                  编辑文本文件。工具提供三种对 oldString 的匹配模式：
                  1. 精确匹配：全文件子串匹配，不限整行。该子串在全文件必须唯一——不唯一时报错会列出出现次数与起始行号，给它补上前后几行锁定唯一那一处。
                  2. 多行匹配：「头串{EditElision.Token}尾串」，可跨行匹配以**头串**开头、**尾串**结尾的整段文本；头串须唯一，不唯一时报错会列出各次起始行，把头串写长即可。
                  3. 单行匹配：「头串{EditElision.Token}」，直接匹配以**头串**开头的整行（替换不影响换行）；头串太短不唯一时报错会列出命中行数，把开头写长。
                  newString 里也可以带 {EditElision.Token}：代表把被省略的原文原样保留，数量必须与 oldString 一致（一处都不写 = 整段换成 newString；数量对不上会失败）。
                  {EditElision.Token} 是字面字符串、不是正则表达式：文件里真有这段字符时精确匹配优先；要写入字面的 {EditElision.Token}，用不带记号的普通编辑。
                  """)]
    internal async Task<string> Edit(
        [Description("文件路径，工作目录的相对路径(也接受非工作目录的绝对路径)。")]
        string filePath,
        [Description("要替换的条目。")] List<FileEdit> edits,
        CancellationToken ct = default)
    {
        if (!_paths.TryResolve(filePath, out string resolved, out string pathError)) return $"[编辑失败] {pathError}";
        // 写目标解析 symlink:锁与落盘都对着真实路径(否则链接被替换成普通文件)
        string full = ResolveWriteTarget(resolved);
        SemaphoreSlim fileLock = LockFor(full);
        await fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            FileEditPlan plan = await FileEditPlanner.PlanFileAsync(full, filePath, edits, ct).ConfigureAwait(false);
            if (!plan.Succeeded) return $"[编辑失败] {plan.Error}";

            await SaveAsync(full, plan.Envelope, plan.NewText, ct).ConfigureAwait(false);

            string diff = FileEditPlanner.RenderDiff(plan.Diff, MaxEditDiffLines, MaxEditDiffLineChars);
            string prefixNote = plan.StrippedLinePrefixes ? "参数里带了 Read 的行号前缀，已去掉后再匹配；以后不要带。" : "";
            // 只说事实：模型没带行号，光说「别带前缀」它不知道该删哪个字符
            if (plan.IndentShift.HasFlag(EIndentShift.Extra))
                prefixNote +=
                    "oldString 每行比文件多了一层行首缩进：Read 每行前「行号+制表符」里的制表符是分隔符，不属于文件内容。已按文件的缩进匹配，newString 也去掉了这一层，请核对下面的差异。";
            if (plan.IndentShift.HasFlag(EIndentShift.Missing))
                prefixNote +=
                    "oldString 每行比文件少了一层行首缩进：Read 每行前「行号+制表符」之后的空白都是文件的缩进。已按文件的缩进匹配，newString 也补上了这一层，请核对下面的差异。";
            // 部分写入时结论放最前、没生效的条目紧随其后：小模型只扫到 diff 会当成全成了，或把整批重发
            string head = plan.IsPartial
                ? $"{FileToolNames.EditSucceededPrefix}{filePath}'（部分成功：{plan.AppliedEdits}/{plan.TotalEdits} 处编辑）。"
                  + $"以下条目没有生效，只需对它们重新 `{FileToolNames.Edit}`，已生效的不要重发：\n{plan.SkippedNote}\n\n已生效的改动："
                : $"{FileToolNames.EditSucceededPrefix}{filePath}'（{edits.Count} 处编辑）。";
            string elisionNote = plan.ElisionNote is { } note ? "\n" + note : "";
            string singleIndentNote = plan.SingleIndentNote is { } single ? "\n" + single : "";
            return $"{head}{prefixNote}{singleIndentNote}{elisionNote}{MemoryListLine(full, plan.NewText)}\n{diff}";
        }
        finally
        {
            fileLock.Release();
        }
    }

    // 写的是记忆笔记时报出它在记忆索引里的样子(ADR 0076):首行空着、只是个标题、改了正文没改首行,当场看得见
    private string MemoryListLine(string full, string text)
    {
        if (!full.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || _paths.RelativeToMemory(full) is not { } name)
            return string.Empty;

        string summary = MemoryIndex.SummaryOf(text);
        return summary.Length > 0
            ? $"\n在记忆索引中显示为：{name} — {summary}"
            : $"\n在记忆索引中显示为：{name}（首行为空，所以没有摘要）";
    }

    // 统一落盘:编码、BOM 与行尾按信封原样还原。先写同目录临时文件再 rename 替换(跨文件系统会失去原子性),
    // 读方永远看到完整的旧或新内容,所以 Read/Grep 不进锁;不 fsync,不保证断电后在盘。
    // 固有代价:rename 会断开硬链接(其它链接仍指向旧 inode),vim 式原子写的通病
    private static async Task SaveAsync(string full, TextFileEnvelope envelope, string content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = Path.Combine(Path.GetDirectoryName(full)!,
            $".{Path.GetFileName(full)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, envelope.ToBytes(content), ct).ConfigureAwait(false);

            // 原子替换会新建 inode,原文件的权限/可执行位必须搬到 temp 再换,
            // 否则编辑一个 755 的脚本后它变成 644(执行位静默丢失)。非 Unix 平台或
            // 权限复制失败都不阻断写入。
            if (File.Exists(full))
            {
                try
                {
                    if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                    {
                        File.SetUnixFileMode(temp, File.GetUnixFileMode(full));
                    }
                }
                catch
                {
                    // 权限读取失败:保留默认权限继续写
                }
            }

            try
            {
                File.Move(temp, full, overwrite: true);
            }
            catch (IOException) when (File.Exists(full))
            {
                // Windows:目标被其它进程打开(未开 FILE_SHARE_DELETE)时 Move 抛 IOException。
                // 回退直接写目标——失去原子性但保住可用性,模型拿到的仍是成功结果而不是裸异常。
                await File.WriteAllBytesAsync(full, envelope.ToBytes(content), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 临时文件清理失败不影响主路径(目标已由 Move 决定)
            }
        }
    }

    // ---- 路径解析 ----

    /// <summary>
    /// 写目标跟随符号链接到真实路径，锁与原子写都对着它做：否则 rename 会把链接<b>本体</b>静默换成
    /// 普通文件，且链接与目标在锁表里拿不同条纹。解析失败（例如文件不存在）回退原路径。
    ///
    /// 已知边界：只解析末段——父目录是链接时别名路径仍拿不同条纹，并发别名编辑可能 lost-update。
    /// 与 <c>ApprovalModeMapper</c>"不解析符号链接"口径一致；全路径 realpath 带来 TOCTOU，不划算。
    /// </summary>
    private static string ResolveWriteTarget(string full)
    {
        try
        {
            FileSystemInfo? target = File.ResolveLinkTarget(full, returnFinalTarget: true);
            return target?.FullName ?? full;
        }
        catch
        {
            return full; // 解析失败（文件不存在等）回退原路径
        }
    }
}