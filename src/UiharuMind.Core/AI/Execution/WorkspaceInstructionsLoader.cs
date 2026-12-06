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
/// 从工作区根目录向上逐层查找项目说明文件(AGENTS.md,兼容 CLAUDE.md),注入 agent 系统提示。
/// 行业惯例:项目自己的构建方式、规范与禁忌写在这里,agent 到哪个工作区就守哪家的规矩。
/// 子仓库常不自带说明文件,规矩写在父仓库——故向上找到第一个即止,直到盘符根。
/// 内容进入装配快照——文件编辑后下一次挂接自动重建生效。
/// </summary>
internal static class WorkspaceInstructionsLoader
{
    private const int MaxChars = 16000; //说明文件也占系统提示预算,超长截断

    private static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>解析结果：文件绝对路径，以及它是否来自工作区根目录之外的祖先。</summary>
    private readonly record struct ResolvedInstructions(string Path, bool FromAncestor);

    /// <summary>
    /// 解析工作区说明文件名:从工作区根向上逐层找,命中第一个文件的名字。
    /// 只做存在性判断、不读内容——指针段点名用，比 <see cref="Load"/> 便宜，
    /// 发消息路径（每轮重拼提示词）上可放心调。
    /// </summary>
    /// <param name="workspacePath">工作区根目录;空表示未绑定</param>
    /// <returns>命中的说明文件名;无则空串</returns>
    public static string ResolveFileName(string? workspacePath)
    {
        ResolvedInstructions resolved = Resolve(workspacePath);
        return string.IsNullOrEmpty(resolved.Path) ? string.Empty : Path.GetFileName(resolved.Path);
    }

    /// <summary>
    /// 从工作区根向上逐层查找说明文件:当前层优先,层内 AGENTS.md 优先于 CLAUDE.md,
    /// 命中第一个即返回;越过全部祖先到盘符根仍无则空路径。
    /// </summary>
    /// <param name="workspacePath">工作区根目录;空表示未绑定</param>
    /// <returns>命中的文件与来源层级;无则空路径</returns>
    private static ResolvedInstructions Resolve(string? workspacePath)
    {
        if (string.IsNullOrEmpty(workspacePath)) return default;

        string root;
        try
        {
            root = Path.GetFullPath(workspacePath);
        }
        catch (Exception e)
        {
            Log.Warning($"Resolve workspace instructions path '{workspacePath}' failed: {e.Message}");
            return default;
        }

        string current = root;
        while (true)
        {
            foreach (string name in FileNames)
            {
                string candidate = Path.Combine(current, name);
                if (File.Exists(candidate))
                {
                    return new ResolvedInstructions(candidate, !string.Equals(current, root, StringComparison.OrdinalIgnoreCase));
                }
            }

            DirectoryInfo? parent = Directory.GetParent(current);
            if (parent is null) return default;
            current = parent.FullName;
        }
    }

    /// <summary>
    /// 加载工作区说明:向上找到的第一个文件,超长截断。
    /// 来自祖先目录时附一行来源提示，免得模型把父仓库的规矩当成当前工作区的。
    /// </summary>
    /// <param name="workspacePath">工作区根目录;空表示未绑定</param>
    /// <returns>说明文本;无文件或读取失败为空串</returns>
    public static string Load(string? workspacePath)
    {
        ResolvedInstructions resolved = Resolve(workspacePath);
        if (string.IsNullOrEmpty(resolved.Path)) return string.Empty;

        try
        {
            string text = File.ReadAllText(resolved.Path).Trim();
            if (text.Length > MaxChars)
            {
                text = $"{text[..MaxChars]}\n…[workspace instructions truncated]";
            }

            if (!resolved.FromAncestor) return text;

            string relative = string.IsNullOrEmpty(workspacePath)
                ? Path.GetFileName(resolved.Path)
                : Path.GetRelativePath(workspacePath, resolved.Path).Replace('\\', '/');
            return $"> 本工作区未自带说明文件，以下为向上找到的父目录规矩（{relative}）。"
                 + "\n> 其中适用于本工作区的部分请遵守；路径、构建命令等以本工作区实际结构为准。\n\n" + text;
        }
        catch (Exception e)
        {
            Log.Warning($"Read workspace instructions '{resolved.Path}' failed: {e.Message}");
            return string.Empty;
        }
    }
}
