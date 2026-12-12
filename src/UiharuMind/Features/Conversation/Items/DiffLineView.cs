/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.Core.Extensions;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 审批卡上的一条 diff 行：参数侧预演（Write/Edit）与结果侧认领（Edit）走的是同一套染色规则
/// </summary>
/// <summary>
/// 编辑审批卡片的一条 diff 行。编码场景的审批体验就是 diff 体验——
/// 裸拼的 old/new 参数文本看不出改了什么,等于逼人盲批。
/// </summary>
public sealed class DiffLineView
{
    private const int MaxDisplayLines = 300; //展示上限,超出折叠为提示行

    /// <summary>行前缀(+/-/空格)</summary>
    public string Prefix { get; private init; } = " ";

    /// <summary>行内容</summary>
    public string Text { get; private init; } = string.Empty;

    /// <summary>是否新增行</summary>
    public bool IsAdded { get; private init; }

    /// <summary>是否删除行</summary>
    public bool IsRemoved { get; private init; }

    /// <summary>预演读文件的大小上限:卡片在 UI 线程上构造,不能为一个巨大文件卡住界面</summary>
    private const long MaxPreviewFileBytes = 1024 * 1024;

    /// <summary>渲染过的 diff 行:前缀(+/-/空格) + 右对齐行号 + 空格 + 正文</summary>
    private static readonly Regex DiffLinePattern = new(@"^([ +-])(\s*\d+) (.*)$", RegexOptions.Compiled);

    /// <summary>
    /// 从编辑类工具调用构建 diff 行;非编辑类工具返回空
    /// </summary>
    /// <param name="call">工具调用</param>
    /// <param name="paths">会话工具的路径口径,用于把模型给的路径解析成真实文件;可空</param>
    /// <returns>diff 行列表</returns>
    public static IReadOnlyList<DiffLineView> BuildForToolCall(FunctionCallContent call, AgentPathResolver? paths = null)
    {
        try
        {
            List<DiffLineView> lines = call.Name switch
            {
                FileToolNames.Write => BuildWriteDiff(call.Arguments),
                FileToolNames.Edit => BuildEditDiff(call.Arguments, paths ?? new AgentPathResolver(null)),
                _ => [],
            };
            return Cap(lines);
        }
        catch
        {
            // diff 只是展示增强,构建失败回退为原始参数摘要。
            // 预演判定"这次编辑必然失败"时也走这里:那种失败在自动编辑档下根本弹不出卡片,
            // 为它单独做一套红字告警,收益抵不上多养一条 UI 分支(见 ADR 0007 的决策记录)
            return [];
        }
    }

    /// <summary>
    /// 从工具结果正文里认出 diff 段并染色；不是编辑结果则返回空（调用方按纯文本渲染）。
    ///
    /// 格式（前缀 + 右对齐行号 + 空格 + 正文）是我们自己在
    /// <see cref="FileEditPlanner.RenderDiff"/> 里定的，认回来是<b>同一份代码两端</b>的事，
    /// 不是解析外部格式。往返测试钉住这层耦合，改了渲染格式不会让这里静默失效。
    ///
    /// 为什么不干跑重算：这张卡片出现在<b>执行之后</b>，文件已经改了，
    /// 拿 oldString 再去匹配必然落空。
    ///
    /// 入口判据：<b>只有 Edit 工具的结果才尝试解析</b>——结果形态由工具语义决定，
    /// 不靠「已修改」回执开头猜（回执文案变了不影响识别，见 ADR 0035）。
    /// 非 diff 文本由解析器的 sawDiffLine 闸门挡掉，失败消息之类自然为空。
    /// </summary>
    /// <param name="resultText">工具结果正文</param>
    /// <param name="toolName">工具名；非 Edit 一律返回空</param>
    /// <returns>diff 行列表；非编辑结果为空</returns>
    public static IReadOnlyList<DiffLineView> ParseToolResult(string? resultText, string? toolName)
    {
        if (string.IsNullOrEmpty(resultText) || toolName != FileToolNames.Edit)
            return [];

        List<DiffLineView> lines = ParseDiffText(resultText);
        return lines.Count == 0 ? [] : Cap(lines);
    }

    /// <summary>
    /// 把一段 diff 正文解析成染色行。不含任何带前缀的 diff 行时返回空（调用方按纯文本渲染）。
    /// 块头（@@）、折叠行（…）、截断提示等不匹配 <see cref="DiffLinePattern"/> 的行按灰色 context 原样保留。
    /// </summary>
    private static List<DiffLineView> ParseDiffText(string text)
    {
        List<DiffLineView> lines = [];
        bool sawDiffLine = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            Match match = DiffLinePattern.Match(line);
            if (!match.Success)
            {
                lines.Add(Context(line)); //块头/折叠行/截断提示原样留着(灰色)
                continue;
            }

            sawDiffLine = true;
            string content = $"{match.Groups[2].Value} {match.Groups[3].Value}";
            lines.Add(match.Groups[1].Value switch
            {
                "+" => Added(content),
                "-" => Removed(content),
                _ => Context(content),
            });
        }

        return sawDiffLine ? lines : [];
    }

    private static List<DiffLineView> BuildWriteDiff(IDictionary<string, object?>? args)
    {
        string? content = GetString(args, "content");
        if (content == null) return [];

        List<DiffLineView> lines = WithHeader(args);
        foreach (string line in content.Replace("\r\n", "\n").Split('\n'))
        {
            lines.Add(Added(line));
        }

        return lines;
    }

    /// <summary>
    /// Edit 的 diff 由 <see cref="FileEditPlanner"/> <b>干跑</b>出来——读真实文件、跑真实匹配,
    /// 因此卡片上看到的就是落盘后的样子,而不是把 oldString/newString 两块裸文本对着摆。
    /// 语义只有一处定义:工具执行与这张卡片调的是同一个纯函数。
    /// </summary>
    private static List<DiffLineView> BuildEditDiff(IDictionary<string, object?>? args, AgentPathResolver paths)
    {
        string? filePath = GetString(args, "filePath");
        if (string.IsNullOrEmpty(filePath)) return [];
        if (args?.TryGetValue("edits", out object? value) != true) return [];

        // 与执行端同一份宽容解析(见 ToolJson.LenientFileEditListConverter):
        // 模型把 edits 发成 JSON 字符串 / 单对象 / underscore 时,执行能成功,预览也必须认得,
        // 否则出现"卡片空白、落盘成功"的盲盒——违背"预览=执行"不变量。
        List<FileEdit>? edits = value switch
        {
            JsonElement element => JsonSerializer.Deserialize(element.GetRawText(), ToolJson.Lenient.GetTypeInfo<List<FileEdit>>()),
            string raw => JsonSerializer.Deserialize(raw, ToolJson.Lenient.GetTypeInfo<List<FileEdit>>()),
            _ => null,
        };
        if (edits is not { Count: > 0 }) return [];

        //没有工作目录可拼时相对路径无从解析,回退成参数摘要
        if (!paths.TryResolve(filePath, out string full)) return [];
        if (!File.Exists(full) || new FileInfo(full).Length > MaxPreviewFileBytes) return [];

        FileEditPlan plan = FileEditPlanner.PlanFile(full, filePath, edits);
        if (!plan.Succeeded) return [];

        List<DiffLineView> lines = WithHeader(args);
        // 部分写入照实标出：用户批准的是比请求少的改动
        if (plan.IsPartial)
        {
            lines.Add(Context($"部分生效：{plan.AppliedEdits}/{plan.TotalEdits} 处编辑，"
                              + $"{string.Join("、", plan.SkippedIndexes.Select(index => $"edits[{index}]"))} 匹配不上，不会写入"));
        }

        // 与模型看到的是同一份：RenderDiff 的输出（折叠/均分预算/单行截断都在那一侧）。
        // 从前这边自己遍历 plan.Diff 渲染、上限 300，卡片比模型看得多——两处上限漂移，
        // 现在统一由 RenderDiff 决定，卡片与模型同文同源（模型侧改了格式，UI 不用另写一套）。
        lines.AddRange(ParseDiffText(FileEditPlanner.RenderDiff(plan.Diff,
            FileEditPlanner.DefaultMaxDiffLines, FileEditPlanner.DefaultMaxDiffLineChars)));
        return lines;
    }

    private static List<DiffLineView> WithHeader(IDictionary<string, object?>? args)
    {
        string? path = GetString(args, "filePath");
        return string.IsNullOrEmpty(path) ? [] : [Context($"@ {path}")];
    }

    private static IReadOnlyList<DiffLineView> Cap(List<DiffLineView> lines)
    {
        if (lines.Count <= MaxDisplayLines) return lines;
        int omitted = lines.Count - MaxDisplayLines;
        lines.RemoveRange(MaxDisplayLines, omitted);
        lines.Add(Context($"…(+{omitted} more lines)"));
        return lines;
    }

    internal static DiffLineView Added(string text) => new() { Prefix = "+", Text = text, IsAdded = true };
    internal static DiffLineView Removed(string text) => new() { Prefix = "-", Text = text, IsRemoved = true };
    internal static DiffLineView Context(string text) => new() { Prefix = " ", Text = text };

    private static string? GetString(IDictionary<string, object?>? args, string name)
    {
        if (args == null || !args.TryGetValue(name, out object? value)) return null;
        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => value?.ToString(),
        };
    }

    private static string? GetJsonString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? GetInt(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;
    }
}
