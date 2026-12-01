using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.Desktop;
using UiharuMind.Core.Core.Utils;

namespace UiharuMind.Core.AI.Execution;

/// <summary>
/// 图片文字识别：传单图、图片路径数组或目录（扫其下的图片）。
/// 文字识别由表现层经 <see cref="IDesktopVision"/> 注入；目录里成功识别超过
/// <see cref="SpillThreshold"/> 张时全文写入草稿目录，结果只回文件路径，不撑爆上下文
/// </summary>
public static class OcrTool
{
    /// <summary>工具名</summary>
    public const string ToolName = "OcrImages";

    /// <summary>草稿目录下放识别结果的子目录</summary>
    public const string ResultsFolder = "ocr";

    /// <summary>目录输入时超过这个成功数就落盘</summary>
    public const int SpillThreshold = 3;

    /// <summary>
    /// 创建识别工具
    /// </summary>
    /// <param name="paths">路径口径（解析工作区/草稿路径、写回可移植路径）</param>
    /// <param name="vision">表现层注入的文字识别；没有时为不可用</param>
    /// <returns>工具实例</returns>
    public static AITool Create(AgentPathResolver paths, IDesktopVision? vision)
    {
        return ToolJson.CreateFunction(
            async ([Description("图片路径：单张图片、多张图片的路径数组，或包含图片的目录路径（只扫该层）。")]
                   string[] images,
                   CancellationToken cancellationToken = default) =>
                await RecognizeAsync(paths, vision, images, cancellationToken).ConfigureAwait(false),
            ToolName,
            "识别图片里的文字。可传单张图片、图片路径数组或一个目录。" +
            "目录里成功识别超过 3 张时全文写入草稿目录，结果只回文件路径。");
    }

    private static async Task<string> RecognizeAsync(AgentPathResolver paths, IDesktopVision? vision,
        string[]? images, CancellationToken cancellationToken)
    {
        if (vision == null) return "Error: 当前环境没有可用的文字识别（OCR）。";
        if (images is null or { Length: 0 }) return "Error: 至少要传一个图片路径或目录路径。";

        List<string> files = new();
        List<string> missing = new();
        bool fromDirectory = false;
        foreach (string image in images)
        {
            if (!paths.TryResolve(image, out string full) || (!File.Exists(full) && !Directory.Exists(full)))
            {
                missing.Add(image);
                continue;
            }

            if (Directory.Exists(full))
            {
                fromDirectory = true;
                files.AddRange(Directory.EnumerateFiles(full).Where(IsImageFile)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                files.Add(full);
            }
        }

        if (missing.Count > 0) return $"Error: 找不到路径：{string.Join(", ", missing)}";
        if (files.Count == 0) return "Error: 没有可识别的图片。";

        List<ImageResult> results = new();
        foreach (string file in files)
        {
            string label = paths.ToPortable(file);
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                IReadOnlyList<DesktopTextLine> lines = await vision.RecognizeAsync(bytes, cancellationToken).ConfigureAwait(false);
                string text = string.Join('\n', lines.Where(x => !string.IsNullOrWhiteSpace(x.Text)).Select(x => x.Text.Trim()));
                results.Add(new ImageResult(label, text, null));
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                results.Add(new ImageResult(label, string.Empty, e.Message));
            }
        }

        int succeeded = results.Count(x => x.Text.Length > 0);
        int failed = results.Count(x => x.Error != null);
        string body = Render(results, succeeded, files.Count);

        if (fromDirectory && succeeded > SpillThreshold)
        {
            string directory = AgentOutputLayout.EnsureDraftSubdirectory(paths.DraftRoot, ResultsFolder);
            string file = AgentOutputLayout.Unique(directory, $"ocr-{DateTime.Now:yyyyMMdd-HHmmss}", ".md");
            await File.WriteAllTextAsync(file, body, cancellationToken).ConfigureAwait(false);
            string note = failed > 0 ? $"，{failed} 张失败" : string.Empty;
            return $"已成功 OCR {succeeded} 张图片{note}。内容已保存到 {paths.ToPortable(file)}";
        }

        return body;
    }

    private static bool IsImageFile(string path) => ImageFormats.MediaTypeFromPath(path, string.Empty).Length > 0;

    private static string Render(IReadOnlyList<ImageResult> results, int succeeded, int total)
    {
        StringBuilder text = new($"已成功 OCR {succeeded} 张图片（共 {total} 张）。\n");
        foreach (ImageResult result in results)
        {
            text.Append("\n## ").Append(result.Path).Append('\n');
            if (result.Error is { } error) text.Append("识别失败：").Append(error).Append('\n');
            else if (result.Text.Length == 0) text.Append("（未识别出文字）\n");
            else text.Append(result.Text).Append('\n');
        }

        return text.ToString();
    }

    private sealed record ImageResult(string Path, string Text, string? Error);
}
