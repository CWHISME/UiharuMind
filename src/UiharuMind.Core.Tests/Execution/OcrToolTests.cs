using System.Text;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools.Accessibility;
using UiharuMind.Core.AI.Execution.Tools.Desktop;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// OCR 工具：单图、图片数组、目录三种入口；目录里成功识别超过三张才落盘，正文只回文件路径；
/// 识别能力是表现层注入的，没挂就报不可用
/// </summary>
public sealed class OcrToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uiharu-ocr-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly string _draft;
    private readonly FakeVision _vision = new();

    public OcrToolTests()
    {
        _workspace = Path.Combine(_root, "workspace");
        _draft = Path.Combine(_root, "draft");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_draft);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private AIFunction Tool(bool withVision = true) => (AIFunction)OcrTool.Create(
        new AgentPathResolver(_workspace, _draft), withVision ? _vision : null);

    private string Image(string name, string text)
    {
        string path = Path.Combine(_workspace, name);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        return name;
    }

    private static async Task<string> Invoke(AIFunction tool, params string[] images) =>
        (await tool.InvokeAsync(new AIFunctionArguments { ["images"] = images }, Token))?.ToString() ?? string.Empty;

    [Fact]
    public async Task SingleImage_ReturnsTheTextInline()
    {
        string result = await Invoke(Tool(), Image("a.png", "第一行\n第二行"));

        Assert.Contains("已成功 OCR 1 张图片（共 1 张）。", result);
        Assert.Contains("## a.png", result);
        Assert.Contains("第一行\n第二行", result);
        Assert.False(Directory.Exists(Path.Combine(_draft, OcrTool.ResultsFolder)));
    }

    [Fact]
    public async Task ImageArray_RecognizesEveryImage()
    {
        string result = await Invoke(Tool(), Image("a.png", "甲"), Image("b.png", "乙"));

        Assert.Contains("已成功 OCR 2 张图片（共 2 张）。", result);
        Assert.Contains("## a.png", result);
        Assert.Contains("## b.png", result);
        Assert.False(Directory.Exists(Path.Combine(_draft, OcrTool.ResultsFolder)));
    }

    /// <summary>目录是唯一会落盘的入口：未超过三张时正文照常内联</summary>
    [Fact]
    public async Task Directory_WithThreeOrFewer_StaysInline()
    {
        CreateDirectory("pages", 3);

        string result = await Invoke(Tool(), "pages");

        Assert.Contains("已成功 OCR 3 张图片（共 3 张）。", result);
        Assert.False(Directory.Exists(Path.Combine(_draft, OcrTool.ResultsFolder)));
    }

    /// <summary>超过三张时全文写进草稿目录，结果只回可移植路径，正文不铺在工具结果里</summary>
    [Fact]
    public async Task Directory_OverThree_WritesFileAndReturnsItsPath()
    {
        CreateDirectory("pages", 4);

        string result = await Invoke(Tool(), "pages");

        Assert.Contains("已成功 OCR 4 张图片。内容已保存到 $DRAFT/ocr/", result);
        string[] files = Directory.EnumerateFiles(Path.Combine(_draft, OcrTool.ResultsFolder)).ToArray();
        string saved = Assert.Single(files);
        string body = await File.ReadAllTextAsync(saved, Token);
        Assert.Contains("已成功 OCR 4 张图片（共 4 张）。", body);
        for (int i = 1; i <= 4; i++) Assert.Contains($"## pages/p{i}.png", body);
        Assert.DoesNotContain("## pages/p1.png", result); //正文没有回灌进上下文
    }

    /// <summary>目录里混着非图片、认不出字的与识别失败的：只按成功张数判落盘，失败照样记在正文里</summary>
    [Fact]
    public async Task Directory_CountsOnlySuccessfulImages_AndReportsFailures()
    {
        CreateDirectory("pages", 3);
        string bad = Path.Combine(_workspace, "pages", "bad.png");
        await File.WriteAllTextAsync(bad, "engine down", Token);
        await File.WriteAllTextAsync(Path.Combine(_workspace, "pages", "note.txt"), "not an image", Token);

        string result = await Invoke(Tool(), "pages");

        Assert.Contains("已成功 OCR 3 张图片（共 4 张）。", result);
        Assert.Contains("识别失败：engine down", result);
        Assert.False(Directory.Exists(Path.Combine(_draft, OcrTool.ResultsFolder)));
    }

    [Fact]
    public async Task MissingPath_AndNoVision_SayWhatToDo()
    {
        Assert.StartsWith("Error: 找不到路径：", await Invoke(Tool(), "nope.png"));
        Assert.StartsWith("Error: 当前环境没有可用的文字识别", await Invoke(Tool(withVision: false), "a.png"));
    }

    private void CreateDirectory(string name, int count)
    {
        string directory = Path.Combine(_workspace, name);
        Directory.CreateDirectory(directory);
        for (int i = 1; i <= count; i++)
        {
            string file = Path.Combine(directory, $"p{i}.png");
            File.WriteAllText(file, $"第{i}页");
        }
    }

    /// <summary>把传进来的字节当成文字回出去的假识别器；"engine down" 字节抛错</summary>
    private sealed class FakeVision : IDesktopVision
    {
        public Task<IReadOnlyList<DesktopTextLine>> RecognizeAsync(byte[] png, CancellationToken cancellationToken)
        {
            string text = Encoding.UTF8.GetString(png);
            if (text == "engine down") throw new InvalidOperationException("engine down");
            IReadOnlyList<DesktopTextLine> lines = text.Split('\n')
                .Select(x => new DesktopTextLine(x, new AxRect(0, 0, 1, 1))).ToList();
            return Task.FromResult(lines);
        }

        public byte[] Mark(byte[] png, IReadOnlyList<DesktopMark> marks) => png;
    }
}
