/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Execution;

/// <summary>
/// 从工作区根目录向上逐层查找项目说明文件(AGENTS.md,兼容 CLAUDE.md),把每层找到的
/// 全文按「远→近」(最上层祖先在前、工作区在后)拼接,注入 agent 系统提示。
/// 项目规矩写在自己的 AGENTS.md,子仓库常不自带、规矩写在父仓库——两份都遵守,
/// 更具体的工作区规矩放在后面。层内 AGENTS.md 优先于 CLAUDE.md,同路径只取一次。
/// 每段用 <c>&lt;workspace_instructions path="..."/&gt;</c> 包裹：标签是明确的 block 边界,
/// 顺带隔开各文件自带的一级标题,免得它们挂到外层「工作区规矩」标题名下。
/// 内容进入装配快照——文件编辑后下一次挂接自动重建生效。
/// </summary>
internal static class WorkspaceInstructionsLoader
{
    private const int MaxChars = 16000; //所有说明文件合计占系统提示预算,超长截断
    private const int DroppedNoteReserve = 64; //给「省略 N 份」提示预留的预算
    private const string InstructionsTag = "workspace_instructions";
    private const string TruncatedSuffix = "\n…[workspace instructions truncated]";

    private static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md"];

    private readonly record struct ResolvedInstructions(string Path, string Display);

    /// <summary>
    /// 向上逐层查找说明文件:每层取优先级最高的一个(AGENTS.md > CLAUDE.md),
    /// 按绝对路径去重,一直走到盘符根。返回顺序为从工作区根向外。
    /// </summary>
    /// <param name="workspacePath">工作区根目录;空表示未绑定</param>
    /// <returns>命中的文件绝对路径与相对工作区的展示名</returns>
    private static List<ResolvedInstructions> Resolve(string? workspacePath)
    {
        List<ResolvedInstructions> result = [];
        if (string.IsNullOrEmpty(workspacePath)) return result;

        string root;
        try
        {
            root = Path.GetFullPath(workspacePath);
        }
        catch (Exception e)
        {
            Log.Warning($"Resolve workspace instructions path '{workspacePath}' failed: {e.Message}");
            return result;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        string current = root;
        while (true)
        {
            foreach (string name in FileNames)
            {
                string candidate = Path.Combine(current, name);
                if (!File.Exists(candidate)) continue;
                if (seen.Add(candidate))
                {
                    string display = Path.GetRelativePath(root, candidate).Replace('\\', '/');
                    result.Add(new ResolvedInstructions(candidate, display));
                }
                break; //本层命中一个即止,AGENTS.md 优先于 CLAUDE.md
            }

            DirectoryInfo? parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
        }
        return result;
    }

    /// <summary>
    /// 加载工作区说明:向上找到的所有文件按「远→近」拼成一段,每段用
    /// <c>&lt;workspace_instructions path="..."/&gt;</c> 包裹并标注来源相对路径。
    /// 预算超限时先丢最上层的文件(更具体的工作区规矩优先保留),单份超长则在标签内按行截断。
    /// </summary>
    /// <param name="workspacePath">工作区根目录;空表示未绑定</param>
    /// <returns>拼接后的说明文本;无文件或读取失败为空串</returns>
    public static string Load(string? workspacePath)
    {
        List<ResolvedInstructions> resolved = Resolve(workspacePath);
        List<string> segments = [];
        foreach (ResolvedInstructions item in resolved)
        {
            string text = ReadText(item.Path);
            if (text.Length > 0)
                segments.Add(Wrap(item.Display, text));
        }
        if (segments.Count == 0) return string.Empty;

        segments.Reverse(); //Resolve 是近→远,拼接要远→近

        // 分隔符与提示行都吃预算,先扣掉再判超限
        const string separator = "\n\n";
        int dropped = 0;
        while (segments.Count > 1 &&
               TotalLength(segments, separator.Length) + DroppedNote(dropped + 1).Length > MaxChars)
        {
            segments.RemoveAt(0); //最上层的先丢,子规矩优先
            dropped++;
        }

        return DroppedNote(dropped) + string.Join(separator, segments);
    }

    /// <summary>包一层标签;正文里的同名标签转义,超长在标签内按行截断,标签恒完整闭合</summary>
    private static string Wrap(string display, string text)
    {
        string open = $"<{InstructionsTag} path=\"{EscapeAttribute(display)}\">\n";
        string close = $"\n</{InstructionsTag}>";
        int budget = Math.Max(1, MaxChars - DroppedNoteReserve - open.Length - close.Length);

        string body = EscapeBody(text);
        if (body.Length > budget)
        {
            int cutBudget = Math.Max(1, budget - TruncatedSuffix.Length);
            string head = body[..cutBudget];
            int cut = head.LastIndexOf('\n');
            body = (cut > 0 ? head[..cut] : head).TrimEnd() + TruncatedSuffix;
        }
        return open + body + close;
    }

    /// <summary>按段求和,含段间分隔符</summary>
    private static int TotalLength(List<string> segments, int separatorLength)
    {
        int total = (segments.Count - 1) * separatorLength;
        foreach (string segment in segments) total += segment.Length;
        return total;
    }

    private static string DroppedNote(int count) =>
        count > 0 ? $"…[省略 {count} 份更上层的说明文件（{MaxChars} 字预算）]\n\n" : string.Empty;

    /// <summary>正文里的起止标签转义,免得提前闭合把后面几段吞进这一段</summary>
    private static string EscapeBody(string text) => text
        .Replace($"<{InstructionsTag}", $"&lt;{InstructionsTag}", StringComparison.OrdinalIgnoreCase)
        .Replace($"</{InstructionsTag}>", $"&lt;/{InstructionsTag}&gt;", StringComparison.OrdinalIgnoreCase);

    private static string EscapeAttribute(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>读取单份说明,读失败记日志并跳过</summary>
    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception e)
        {
            Log.Warning($"Read workspace instructions '{path}' failed: {e.Message}");
            return string.Empty;
        }
    }
}
