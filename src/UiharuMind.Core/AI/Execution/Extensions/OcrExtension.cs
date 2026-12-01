using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools.Desktop;

namespace UiharuMind.Core.AI.Execution.Extensions;

/// <summary>
/// 图片文字识别扩展。识别能力由表现层注入（<see cref="IDesktopVision"/>），Core 不认识图像库；
/// 没挂识别器时照样列出，调用时说明不可用
/// </summary>
public sealed class OcrExtension : BuiltinExtension
{
    /// <summary>规格单例</summary>
    public static readonly OcrExtension Spec = new();

    public override string Name => BuiltinExtensions.Ocr;

    public override string Guide =>
        "识别本地图片里的文字：传单张图片、图片路径数组，或一个目录（只扫该层）。" +
        "目录里成功识别超过三张时，全文写入草稿目录，结果只回文件路径。";

    public override string Summary => "识别图片里的文字，支持单图、图片数组和目录";

    public override IReadOnlyList<(string Command, string ToolName)> CommandNames =>
        [(BuiltinExtensions.OcrRecognize, OcrTool.ToolName)];

    protected override BuiltinExtension CreateAssembled(AgentToolResources resources,
        EReadImageMode imageMode, bool mountFiles)
    {
        OcrExtension assembled = new();
        if (resources.Desktop?.Vision is not { } vision)
        {
            assembled.SetUnavailable("当前环境没有可用的文字识别（OCR）。");
            return assembled;
        }

        assembled.SetCommands(Bind([OcrTool.Create(resources.Paths, vision)]));
        return assembled;
    }
}
