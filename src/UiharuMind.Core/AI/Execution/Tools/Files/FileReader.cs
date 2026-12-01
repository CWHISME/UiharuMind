using System.Text;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.Utils;

namespace UiharuMind.Core.AI.Execution.Files;

/// <summary>Read 读到图片时怎么办。随装配定：话里指名的工具必须真的挂着</summary>
public enum EReadImageMode
{
    /// <summary>这次装配看不了图，如实说</summary>
    None,

    /// <summary>视觉模型：附图给它自己看（ADR 0053）</summary>
    Attach,

    /// <summary>非视觉模型：指向 AnalyzeImage</summary>
    PointToAnalyzeImage,
}

/// <summary>
/// Read 工具的实现。按路径后缀分流：JPEG/PNG/GIF/WebP 按 <see cref="EReadImageMode"/> 处理，
/// 其余按探测出的编码读成一段文本；图片的具体格式仍按内容嗅探，声明的 MIME 不作数。
/// 编码与知识库、Edit/Write 同一份口径（<see cref="TextEncodingDetector"/>），于是 Read 给模型看的，
/// 就是 Edit 拿去匹配、写回时还原的那份正文。
///
/// 附注只在需要时出现，统一贴在正文之后：截断时给行号范围、总行数与续读的 offset；非 UTF-8 时注明编码。
/// 读不了时说清是空文件、越界还是二进制；找不到时顺手列出工作区里的同名文件——
/// 实测找不到多半是目录猜错了，这样省掉模型再跑一次 Glob。
/// </summary>
internal sealed class FileReader
{
    /// <summary>未显式传 limit 时的行数上限</summary>
    internal const int DefaultLineLimit = 2000;

    /// <summary>
    /// 单次返回的总量上限，按 <b>UTF-8 字节</b>算而不是字符：中文约 1~1.5 字符/token，
    /// 按字符算实际能放进标称值三四倍的 token。与 Grep 的正文预算同为 16KB（约 4–5k token，代码约四五百行）：
    /// 本地小模型的上下文经不起一次读掉近万；截断时附大纲，按行号再读要的段。要全文走 <see cref="WholeFile"/>。
    /// </summary>
    internal const int MaxTotalBytes = 16 * 1024;

    /// <summary>limit 传它 = 读全文且不设字节上限（工具侧的 whole=true）</summary>
    internal const int WholeFile = -1;

    /// <summary>
    /// 显式传了 limit 时的总量上限：模型点名要几行就尽量给满（800 行代码约 30KB），
    /// 只防弱模型随手传 limit=4000 这类一次吃掉几万 token 的读法
    /// </summary>
    internal const int MaxExplicitBytes = 64 * 1024;

    /// <summary>单行截断（压缩产物一行可达数百 KB）</summary>
    internal const int MaxLineChars = 2000;

    private const int MaxSameNameFiles = 5;
    private static readonly TimeSpan SameNameSearchBudget = TimeSpan.FromSeconds(2); //找同名只是顺手，大工作区不能拖住这次调用

    private readonly AgentPathResolver _paths;
    private readonly SimpleGlobber _glob;
    private readonly EReadImageMode _imageMode;
    private readonly ImagePreview.ImageDownscaler? _downscaler;
    private readonly Func<byte[], bool>? _attachedImageVisible; //图已随本轮用户消息附在眼前时只回提示，见 TurnAttachedImages
    private readonly string? _truncationHint; //截断时追加的去处提示；Summary 没挂时为 null

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="paths">路径口径</param>
    /// <param name="imageMode">读到图片时怎么办</param>
    /// <param name="downscaler">看图的缩图器；null 原样复制</param>
    /// <param name="offerSummary">截断时是否提示可交给 Summary（它真的挂着才提）</param>
    /// <param name="attachedImageVisible">
    /// 图片（缩好的那一份）是否已随本轮用户消息附在眼前（见 <see cref="TurnAttachedImages"/>）；
    /// null 表示不做这个判断
    /// </param>
    public FileReader(AgentPathResolver paths, EReadImageMode imageMode, ImagePreview.ImageDownscaler? downscaler,
        bool offerSummary = false, Func<byte[], bool>? attachedImageVisible = null)
    {
        _paths = paths;
        _glob = new SimpleGlobber(paths);
        _imageMode = imageMode;
        _downscaler = downscaler;
        _attachedImageVisible = attachedImageVisible;
        // 大文件要「整体理解」时不该一页页翻：交给 Summary 带着意图去读，主会话只收结论。
        // 不在 Read 里自动总结——Read 是 Edit 的原文来源，且它不知道模型读的目的
        _truncationHint = offerSummary ? $"要整体理解这份文件，可交给 `{BrainTool.ToolName}`，task 里写清要什么。" : null;
    }

    /// <summary>
    /// 读一个文件的正文
    /// </summary>
    /// <param name="filePath">模型给的路径</param>
    /// <param name="offset">起始行（从 1 起）；负数从文件末尾倒数</param>
    /// <param name="limit">最多几行；<see cref="WholeFile"/> 读全文且不设字节上限</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>工具结果</returns>
    public Task<string> ReadAsync(string filePath, int offset, int? limit, CancellationToken ct) =>
        ReadAsync(filePath, offset, limit, outline: false, ct);

    /// <summary>
    /// 读一个文件
    /// </summary>
    /// <param name="filePath">模型给的路径</param>
    /// <param name="offset">起始行（从 1 起）；负数从文件末尾倒数</param>
    /// <param name="limit">最多几行；<see cref="WholeFile"/> 读全文且不设字节上限</param>
    /// <param name="outline">只要文件大纲，不要正文</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>工具结果</returns>
    public async Task<string> ReadAsync(string filePath, int offset, int? limit, bool outline, CancellationToken ct)
    {
        if (!_paths.TryResolve(filePath, out string full, out string pathError)) return pathError;
        if (_paths.RelativeToMemory(full) == ".") return ReadMemoryIndex();
        // 目录由工具层的 Read 接手（列直接子项）；这里只是兜底：真走到说明调用方绕过了工具面
        if (Directory.Exists(full)) return $"'{filePath}' 是目录，不能当文件读。";
        if (!File.Exists(full))
        {
            // 多图拼接：完整路径解析不到才按分号拆——路径本身带分号的真实文件在上游已按单文件处理
            if (filePath.IndexOf(';') >= 0) return await ReadImageBatchAsync(filePath, ct).ConfigureAwait(false);
            return await NotFoundAsync(filePath, full, ct).ConfigureAwait(false);
        }

        // 按后缀分流：与投影、工具卡同一口径；具体格式由 AttachAsync 按内容嗅探
        if (ImagePreview.IsImagePath(filePath)) return await ReadImageAsync(filePath, full, ct).ConfigureAwait(false);

        if (outline)
        {
            string result = await ReadOutlineAsync(filePath, full, ct).ConfigureAwait(false);
            return offset != 1 || limit != null ? result + "\n[outline 模式只返回大纲，已忽略 offset 与 limit]" : result;
        }

        long size = new FileInfo(full).Length;
        return size <= TextFileLoader.WholeFileBytes
            ? await ReadWholeAsync(filePath, full, offset, limit, _truncationHint, ct).ConfigureAwait(false)
            : ReadStreaming(filePath, full, size, offset, limit, _truncationHint);
    }

    // 读记忆目录本身 = 读记忆索引:每份笔记一行「文件名 — 首行摘要」
    private string ReadMemoryIndex() =>
        MemoryIndex.Build(_paths.MemoryRoot, string.Empty, AgentSettingConfig.Current.MemoryIndexBudget)
        ?? "记忆目录里还没有笔记。";

    private Task<string> ReadImageAsync(string filePath, string full, CancellationToken ct) => _imageMode switch
    {
        EReadImageMode.Attach => ImagePreview.AttachAsync(_paths, filePath, full, _downscaler, ct, _attachedImageVisible),
        EReadImageMode.PointToAnalyzeImage => ImagePreview.DescribeAsync(filePath, full,
            $"你自己看不了图片，可以让 `{VisionTool.ToolName}` 帮你看。", ct),
        _ => ImagePreview.DescribeAsync(filePath, full, "本会话无法查看图片。", ct),
    };

    /// <summary>
    /// 多图拼接：filePath 里用分号拼了多张图片（"a.png;b.png"）。只在完整路径不存在时走到这里——
    /// 路径本身带分号的真实文件已在上游按单文件处理，不会误拆。
    /// 任一入口不是图片、任一文件缺失就整体报错（与 AnalyzeImage 同一口径），不搞「缺的跳过、剩的 Attach」
    /// </summary>
    private async Task<string> ReadImageBatchAsync(string filePath, CancellationToken ct)
    {
        string[] parts = filePath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > VisionTool.MaxImages)
        {
            return $"Error: 单次最多拼接 {VisionTool.MaxImages} 张图片。";
        }

        List<string> notImages = new();
        List<string> missing = new();
        foreach (string part in parts)
        {
            if (!ImagePreview.IsImagePath(part))
            {
                notImages.Add(part);
                continue;
            }

            if (!_paths.TryResolve(part, out string full) || !File.Exists(full)) missing.Add(part);
        }

        if (notImages.Count > 0 || missing.Count > 0)
        {
            List<string> problems = new();
            if (notImages.Count > 0)
            {
                problems.Add($"这些不是图片（后缀须为 .png/.jpg/.jpeg/.webp/.gif）：{string.Join(", ", notImages)}");
            }

            if (missing.Count > 0) problems.Add($"找不到图片文件：{string.Join(", ", missing)}");
            return $"Error: 图片拼接失败——{string.Join("；", problems)}。文本请用单路径 Read。";
        }

        List<string> results = new();
        foreach (string part in parts)
        {
            // 存在性已校验过，这里只取解析出的绝对路径；解析失败是防御性跳过（不应发生）
            if (!_paths.TryResolve(part, out string full, out _)) continue;
            results.Add(await ReadImageAsync(part, full, ct).ConfigureAwait(false));
        }

        return string.Join("\n", results);
    }

    private static async Task<string> ReadWholeAsync(string filePath, string full, int offset, int? limit,
        string? truncationHint, CancellationToken ct)
    {
        DecodedText decoded = await TextFileLoader.ReadAllAsync(full, ct).ConfigureAwait(false);
        if (decoded.IsBinary) return BinaryNotice(filePath, decoded.ByteCount);

        string text = decoded.Text;
        List<TextLine> lines = TextLines.Split(text);
        if (lines.Count == 0) return $"文件 '{filePath}' 是空的。";

        int start = StartLine(offset, lines.Count);
        if (start > lines.Count) return $"offset {offset} 超出了 '{filePath}' 的末尾（共 {lines.Count} 行）。";

        ReadWindow window = TakeWindow(lines.Skip(start - 1).Select(line => TextLines.Text(text, line)), limit, start);
        // 只在从头读、被截断时附大纲：此时模型还不知道文件长什么样；带 offset 翻页时它已经看过了。
        // 自己传了 limit 的，文件至少是所读的两倍长才附：limit=50 读 120 行的文件翻一页就完，不值约 1k token；
        // limit=80 读 1500 行的文件却正需要它（实测模型常这样浅读一段就停）。
        // 流式读的大文件（>8MB）不附——多是日志与生成物，为它多扫一遍不值，只提示可以要
        string? outline = window.HasMore && start == 1 && (limit == null || lines.Count >= window.Lines.Count * 2)
            ? FileOutline.Render(filePath, lines.Select(line => TextLines.Text(text, line)), shownThrough: window.Lines.Count)
            : null;
        return Render(window, start, limit, $"共 {lines.Count} 行", EncodingNote(decoded.Probe), outline, truncationHint);
    }

    private static async Task<string> ReadOutlineAsync(string filePath, string full, CancellationToken ct)
    {
        if (!FileOutline.Supports(filePath))
        {
            return $"'{filePath}' 的类型没有大纲（支持 {FileOutline.SupportedExtensions}）；去掉 outline 读正文，或用 `{FileToolNames.Grep}` 定位。";
        }

        (_, IEnumerable<string>? lines) = await TextFileLoader.ReadLinesAsync(full, ct).ConfigureAwait(false);
        if (lines == null) return BinaryNotice(filePath, new FileInfo(full).Length);

        return FileOutline.Render(filePath, lines, FileOutline.MaxRequestedEntries)
               ?? $"'{filePath}' 里没有抽出结构（类型、函数或标题），去掉 outline 读正文。";
    }

    // 大文件不整份进内存：编码只看开头一段，总行数只在倒数读时才数（要多扫一遍）
    private static string ReadStreaming(string filePath, string full, long size, int offset, int? limit,
        string? truncationHint)
    {
        TextEncodingProbe probe = TextFileLoader.ProbeHead(full);
        if (probe.Verdict == ETextEncodingVerdict.Binary) return BinaryNotice(filePath, size);

        int? total = offset < 0 ? TextFileLoader.StreamLines(full, probe).Count() : null;
        int start = StartLine(offset, total ?? 0);
        ReadWindow window = TakeWindow(TextFileLoader.StreamLines(full, probe).Skip(start - 1), limit, start);
        if (window.Lines.Count == 0) return $"offset {offset} 超出了 '{filePath}' 的末尾。";

        string totalText = total is { } count
            ? $"共 {count} 行"
            : $"文件共 {GameUtils.FormatBytes(size)}，未统计行数";
        string? outlineHint = FileOutline.Supports(filePath) ? "要看文件结构可传 outline=true。" : null;
        return Render(window, start, limit, totalText, EncodingNote(probe), outlineHint, truncationHint);
    }

    // 负数从末尾倒数：-100 是最后 100 行。0 与 1 一样从头读
    private static int StartLine(int offset, int total) =>
        offset < 0 ? Math.Max(1, total + offset + 1) : Math.Max(1, offset);

    // ByteCapped：是字节上限而不是行数截的
    private readonly record struct ReadWindow(List<string> Lines, bool HasMore, bool ByteCapped);

    private static ReadWindow TakeWindow(IEnumerable<string> lines, int? limit, int startLine)
    {
        // WholeFile：全文读模式，绕过字节上限。其余不传 limit 时套默认窗口，总量另设保险——
        // 编码会话一次误读大文件就是几万 token，截断必须由工具侧兜底。
        // 预算连行号前缀一起算：数的是模型真拿到的字节
        bool fullFile = limit == WholeFile;
        int maxLines = fullFile ? int.MaxValue : Math.Max(1, limit ?? DefaultLineLimit);
        int maxBytes = limit == null ? MaxTotalBytes : MaxExplicitBytes;
        List<string> window = new();
        int totalBytes = 0;
        foreach (string line in lines)
        {
            if (!fullFile && window.Count >= maxLines) return new ReadWindow(window, true, false);
            if (!fullFile && totalBytes >= maxBytes) return new ReadWindow(window, true, true);

            string shown = line.Length > MaxLineChars ? ToolOutputTruncation.TruncateLine(line, MaxLineChars) : line;
            totalBytes += Encoding.UTF8.GetByteCount(ReadLineNumbers.PrefixFor(startLine + window.Count))
                         + Encoding.UTF8.GetByteCount(shown) + 1;
            window.Add(shown);
        }

        return new ReadWindow(window, false, false);
    }

    private static string Render(ReadWindow window, int start, int? limit, string total, string? encodingNote,
        string? outline, string? truncationHint)
    {
        StringBuilder sb = new(ReadLineNumbers.Format(window.Lines, start));
        if (!window.HasMore)
        {
            // 读到末尾也说一声：模型据此确认看全了，不必再试探下一页
            sb.Append("\n[已到文件末尾，共 ").Append(start + window.Lines.Count - 1).Append(" 行]");
        }
        else
        {
            // 带上总量：光说"续读 offset=31"，模型不知道是再翻一页就完还是要翻六十页，
            // 也就无从判断该继续翻还是改用 Grep 定位
            int next = start + window.Lines.Count;
            sb.Append('\n').Append(ReadTruncationNote.Format(start, next - 1, total, next));
            // 点名要了 limit 却没给满，得说清是上限截的，否则模型以为文件就到这里
            if (limit > 0 && window.ByteCapped)
                sb.Append($"\n[单次最多返回 {MaxExplicitBytes / 1024}KB，所传 limit={limit} 没读满]");
            if (outline != null) sb.Append("\n\n").Append(outline);
            // 自己传了 limit 就是在按段读，不必再指去处
            if (truncationHint != null && limit == null) sb.Append('\n').Append(truncationHint);
        }

        if (encodingNote != null) sb.Append('\n').Append(encodingNote);
        return sb.ToString();
    }

    // 只在不是 UTF-8 时说：模型若改用 Shell 或脚本动这个文件，得知道它是什么编码
    private static string? EncodingNote(TextEncodingProbe probe) => probe.Verdict switch
    {
        ETextEncodingVerdict.Unknown => "[未能识别编码，非 ASCII 文字可能是乱码]",
        _ when probe.IsUtf8 => null,
        _ => $"[编码：{probe.Encoding!.WebName}]",
    };

    private static string BinaryNotice(string filePath, long size) =>
        $"'{filePath}' 是二进制文件（{GameUtils.FormatBytes(size)}），无法按文本显示。";

    private async Task<string> NotFoundAsync(string filePath, string full, CancellationToken ct)
    {
        string missing = $"找不到文件 '{filePath}'。";
        string name = Path.GetFileName(full);
        if (name.IndexOfAny(['*', '?']) >= 0)
        {
            return $"{missing}filePath 只接受一个确切路径；按模式匹配用 `{FileToolNames.Glob}`。";
        }

        // 只在工作区里找；名字里带 glob 元字符的不找，拼进模式会被当成通配
        bool searchable = name.Length > 0 && name.IndexOfAny(['[', ']', '{', '}']) < 0
                          && _paths.WorkspaceRoot.Length > 0
                          && SearchRoot.NearestExistingAncestorWithin(_paths.WorkspaceRoot, full) != null;
        if (!searchable) return missing;

        IReadOnlyList<string> sameName = await FindSameNameAsync(name, ct).ConfigureAwait(false);
        return sameName.Count == 0
            ? missing
            : $"{missing}工作目录里有这些同名文件：\n"
              + string.Join('\n', sameName.Select(path => "- " + path));
    }

    private async Task<IReadOnlyList<string>> FindSameNameAsync(string name, CancellationToken ct)
    {
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(SameNameSearchBudget);
        try
        {
            GlobOutcome outcome = await _glob.SearchAsync("**/" + name, maxResults: MaxSameNameFiles, ct: budget.Token)
                .ConfigureAwait(false);
            return outcome.Entries.Where(entry => !entry.IsDirectory).Select(entry => entry.Path).ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }
}
