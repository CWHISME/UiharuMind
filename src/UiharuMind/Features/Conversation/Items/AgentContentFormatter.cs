/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.Browser;
using UiharuMind.Core.AI.Execution.Tools.Scheduler;
using UiharuMind.Core.AI.Execution.Tools.Skills;
using UiharuMind.Core.AI.Execution.Tools.WebTools;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// AIContent → 卡片：工具图标与参数摘要
/// </summary>
/// <summary>
/// AIContent 展示辅助:工具卡片的图标与参数摘要
/// </summary>
public static class AgentContentFormatter
{
    /// <summary>框架内务工具(todo/mode),不进事件流卡片</summary>
    public static bool IsHousekeepingTool(string toolName)
    {
        return toolName.StartsWith("todos_", System.StringComparison.Ordinal) ||
               toolName is "mode_set" or "mode_get";
    }

    /// <summary>
    /// 工具图标：SVG 图标名（ThemedSvgIcon 的 IconName），不是 emoji——
    /// emoji 走系统回退字体，墨迹经常顶穿行盒被裁（🔧 顶部 clipped），基线也各平台不一。
    /// </summary>
    /// <param name="toolName">工具名</param>
    /// <returns>图标名</returns>
    public static string GetToolIconName(string toolName)
    {
        if (CharacterRunnerFactory.IsShellCommandTool(toolName)) return "terminal";
        // 曾经认的是 file_access_ 前缀(MFA 自带文件工具的命名),而我们那批工具早就自建改名了,
        // 症状是文件工具的卡片一律显示通用扳手。名字改由 FileToolNames 提供,不再各写字面量
        if (toolName == FileToolNames.Read) return "file-text";
        if (toolName == FileToolNames.Write) return "file-plus-corner";
        if (toolName == FileToolNames.Edit) return "pencil";
        if (toolName == FileToolNames.Glob) return "file-search";
        if (toolName == FileToolNames.Grep) return "search";
        if (toolName == WebSearchTool.ToolName) return "globe";
        if (toolName == WebFetchTool.ToolName) return "square-arrow-out-up-right";
        // 兜底：以后新增文件工具先有个像样的图标，而不是扳手
        if (FileToolNames.All.Contains(toolName)) return "file-text";
        if (toolName is "load_skill" or "read_skill_resource" or "run_skill_script" or LoadSkillTool.ToolName) return "sparkles";
        if (toolName == VisionTool.ToolName) return "eye";
        if (toolName == SchedulerTools.ToolName) return "clock";
        // 旧历史里委派工具叫 SendMessage(ADR 0065 之前);群发言工具也叫这个名字,一并用机器人图标
        if (toolName is SubAgentTool.ToolName or SubAgentTool.MessageToolName) return "bot";
        // 扩展调用的卡按内层工具名画（ADR 0079）：浏览器、生图、音频各有其类
        if (toolName is BrowserTools.SnapshotToolName or BrowserTools.NavigateToolName or BrowserTools.ActToolName
            or BrowserTools.HandoffToolName) return "globe";
        if (toolName == ImageGenerationTool.ToolName) return "image";
        if (toolName is SynthesizeSpeechTool.ToolName or TranscribeAudioTool.ToolName) return "audio-lines";
        if (toolName == ExtensionCalls.HelpName) return "search";
        return "wrench";
    }

    
    private const int MaxSummaryValueChars = 60;                        //折叠标题栏是一行,摘要里任何一段都不该超过这个长度
    private const int HeadChars = 26;                                   // 头
    private const int TailChars = MaxSummaryValueChars - 1 - HeadChars; // 尾，减去 "…"
    
    /// <summary>
    /// 摘要优先认的参数键。<c>filePath</c> 曾经不在里面,而文件工具的路径参数正是它——
    /// 于是 Read/Write/Edit 全都落到兜底分支,把参数原样摊开当摘要。
    /// Edit 那种结构化参数摊出来就是一行转义过的 <c>[{"oldString": "…\n…"}]</c>,毫无可读性。
    /// </summary>
    private static readonly string[] PrimaryArgumentKeys =
        ["command", "filePath", "path", "pattern", "query", "skillName", "displayName", "imagePath", "task"];

    /// <summary>按路径口径收窄的那几个键(其余按普通文本收窄)</summary>
    private static readonly string[] PathArgumentKeys = ["filePath", "path", "imagePath"];

    /// <summary>
    /// 提取参数摘要(命令原文 / 文件路径 / 首个字符串参数)。
    /// 结构化参数只给条数不给内容——内容在展开后的 diff 里看得清楚得多。
    /// </summary>
    /// <param name="call">工具调用</param>
    /// <param name="workspaceRoot">工作目录:路径参数在它之下时显示成相对路径,可空</param>
    /// <returns>摘要文本</returns>
    public static string SummarizeArguments(FunctionCallContent call, string? workspaceRoot = null)
    {
        if (call.Arguments == null || call.Arguments.Count == 0) return string.Empty;
        // 查扩展：扩展名在前，否则摘要只剩一个命令名，看不出查的是谁
        if (call.Name == ExtensionCalls.HelpName)
        {
            (string? extension, string? command) = ExtensionCalls.ReadHelpTarget(call.Arguments);
            return $"{extension} {command}".Trim();
        }

        foreach (string key in PrimaryArgumentKeys)
        {
            if (!call.Arguments.TryGetValue(key, out object? value) || value == null) continue;

            string text = PathArgumentKeys.Contains(key)
                ? ShortenPath(value.ToString(), workspaceRoot)
                : Shorten(value.ToString());
            if (text.Length == 0) continue;

            int edits = CountArrayItems(call.Arguments, "edits");
            return edits > 0 ? $"{text}  ({edits} edit{(edits == 1 ? string.Empty : "s")})" : text;
        }

        return string.Join(", ", call.Arguments.Take(2).Select(x => $"{x.Key}: {Shorten(x.Value?.ToString())}"));
    }

    /// <summary>
    /// 取工具调用涉及的文件路径，供全文窗按扩展名选语法高亮。
    /// <b>不猜内容</b>——只认参数里明写的路径键，没有就返回空
    /// </summary>
    /// <param name="call">工具调用</param>
    /// <returns>文件路径；该工具不涉及文件时为空串</returns>
    public static string GetFilePath(FunctionCallContent call)
    {
        if (call.Arguments == null) return string.Empty;

        foreach (string key in PathArgumentKeys)
        {
            if (call.Arguments.TryGetValue(key, out object? value) && value != null)
            {
                string path = value.ToString() ?? string.Empty;
                if (path.Length > 0) return path;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 取 Read 的 offset 参数，供全文窗对齐行号；没有或不是整数时为 1
    /// </summary>
    /// <param name="call">工具调用</param>
    /// <returns>offset</returns>
    public static int GetReadOffset(FunctionCallContent call)
    {
        return call.Arguments != null && call.Arguments.TryGetValue("offset", out object? value)
                                      && int.TryParse(value?.ToString(), out int offset)
            ? offset
            : 1;
    }

    /// <summary>数组参数的元素个数;不是数组则为 0</summary>
    private static int CountArrayItems(IDictionary<string, object?> args, string name)
    {
        return args.TryGetValue(name, out object? value) &&
               value is JsonElement { ValueKind: JsonValueKind.Array } array
            ? array.GetArrayLength()
            : 0;
    }

    /// <summary>
    /// 路径只做<b>语义</b>收窄:工作区内转相对路径,之外保持绝对(越界可见)。
    ///
    /// 长度不管:摘要列是 <c>TextTrimming=PathSegmentEllipsis</c>,窄列下排版引擎
    /// 按目录段折叠中间、文件名永远可见,比内容层按固定 60 字保尾更贴合实际宽度。
    /// 其余两个消费者(审批卡换行、转录喂卡片)对长串也都是优雅溢出。
    /// </summary>
    private static string ShortenPath(string? path, string? workspaceRoot)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        string display = path.Trim();
        if (!string.IsNullOrEmpty(workspaceRoot) && Path.IsPathRooted(display))
        {
            try
            {
                string relative = Path.GetRelativePath(workspaceRoot, display);
                // 回溯到工作区之外时保持绝对路径:"../../etc/hosts" 比绝对路径更难读,也更看不出越界
                if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    display = relative.Replace('\\', '/');
            }
            catch (ArgumentException)
            {
                // 路径含非法字符,按原样返回
            }
        }

        return display;
    }
    
    private static string Shorten(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string flat = text.Replace("\\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length <= MaxSummaryValueChars
            ? flat
            : string.Concat(
                flat.AsSpan(0, HeadChars),
                "…",
                flat.AsSpan(flat.Length - TailChars).TrimStart());
    }
}
