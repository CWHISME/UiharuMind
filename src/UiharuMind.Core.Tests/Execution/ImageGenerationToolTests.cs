using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.ImageGeneration;
using UiharuMind.Core.AI.ImageGeneration.Dialects;
using UiharuMind.Core.Tests.Utils;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// GenerateImage 的工具侧：入参校验、产出落进草稿目录、结果只给路径、失败按类给「此刻该怎么办」。
/// 回退链本身见 ImageGenerationServiceTests
/// </summary>
public sealed class ImageGenerationToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uiharu-imagegen-" + Guid.NewGuid().ToString("N"));

    private sealed class RecordingDialect(ImageOutcome outcome) : IImageDialect
    {
        public ImageRequest? LastRequest { get; private set; }

        public Task<ImageOutcome> GenerateAsync(ImageModelInfo model, ImageRequest request,
            IProgress<ImageProgress>? progress, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(outcome);
        }
    }

    /// <summary>按模型给结果：点名几家时，谁成谁败要能分开设，也要看得出谁真被叫了</summary>
    private sealed class ModelDialect(Func<ImageModelInfo, ImageOutcome> outcome) : IImageDialect
    {
        public List<string> Calls { get; } = new();

        public Task<ImageOutcome> GenerateAsync(ImageModelInfo model, ImageRequest request,
            IProgress<ImageProgress>? progress, CancellationToken ct)
        {
            Calls.Add(model.Name);
            return Task.FromResult(outcome(model));
        }
    }

    private string Workspace => Path.Combine(_root, "workspace");

    private string Draft => Path.Combine(_root, "draft");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static ImageModelInfo Model(string name) =>
        new() { Name = name, Endpoint = "https://example.com/v1", ModelId = name };

    private static ImageGenerationService Service(IImageDialect dialect, params ImageModelInfo[] models) =>
        new(() => models, _ => dialect, (_, _) => Task.FromResult(TestImages.Png(1, 1)));

    private async Task<string> Invoke(IImageDialect dialect, string prompt, string[]? images = null,
        string? aspectRatio = null) =>
        await Invoke(Service(dialect, Model("painter")), prompt, images, aspectRatio);

    private async Task<string> Invoke(ImageGenerationService service, string prompt, string[]? images = null,
        string? aspectRatio = null, string[]? models = null)
    {
        Directory.CreateDirectory(Workspace);
        AIFunction tool = (AIFunction)ImageGenerationTool.Create(new AgentPathResolver(Workspace, Draft), service);

        object? raw = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["prompt"] = prompt,
            ["images"] = images,
            ["aspectRatio"] = aspectRatio,
            ["models"] = models,
        }, TestContext.Current.CancellationToken);
        return raw is JsonElement { ValueKind: JsonValueKind.String } element
            ? element.GetString() ?? string.Empty
            : raw?.ToString() ?? string.Empty;
    }

    private static RecordingDialect Drawing() => new(new ImageOutcome { Images = [new ImageOutput(TestImages.Png(8, 8), null)] });

    [Fact]
    public async Task Success_SavesIntoDraftAndReturnsShorthandPath()
    {
        string result = await Invoke(Drawing(), "A red fox");

        string saved = Assert.Single(ImageGenerationTool.ParseSavedPaths(result));
        Assert.StartsWith("$DRAFT/images/", saved);
        Assert.EndsWith("-a-red-fox.png", saved);
        Assert.Single(Directory.GetFiles(Path.Combine(Draft, AgentOutputLayout.ImagesFolder)));
        Assert.Contains("由 painter 生成", result);
        Assert.DoesNotContain("file://", result); //图不进结果,完整路径也不进:贴图的前缀系统提示里有
    }

    [Fact]
    public async Task Edit_LoadsInputsInOrderAndSniffsTheirType()
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllBytesAsync(Path.Combine(Workspace, "main.dat"), TestImages.Jpeg(4, 3), TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(Workspace, "ref.png"), TestImages.Png(2, 2), TestContext.Current.CancellationToken);
        RecordingDialect dialect = Drawing();

        await Invoke(dialect, "make it night", ["main.dat", "ref.png"], "16:9");

        ImageRequest request = dialect.LastRequest!;
        Assert.Equal(["image/jpeg", "image/png"], request.Images.Select(i => i.MediaType));
        Assert.Equal(new ImageAspectRatio(16, 9), request.AspectRatio);
    }

    [Fact]
    public async Task MissingAndNonImageInputs_AreRejectedBeforeAnyCall()
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "notes.txt"), "hello", TestContext.Current.CancellationToken);
        RecordingDialect dialect = Drawing();

        string missing = await Invoke(dialect, "x", ["nope.png"]);
        string notImage = await Invoke(dialect, "x", ["notes.txt"]);

        Assert.Contains("找不到图片文件：nope.png", missing);
        Assert.Contains("不是 PNG、JPEG、GIF 或 WebP 图片：notes.txt", notImage);
        Assert.Null(dialect.LastRequest);
    }

    /// <summary>GIF 原样作为编辑输入，不被判成不支持</summary>
    [Fact]
    public async Task GifInput_IsAccepted()
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllBytesAsync(Path.Combine(Workspace, "anim.gif"), TestImages.Gif(4, 3),
            TestContext.Current.CancellationToken);
        RecordingDialect dialect = Drawing();

        string result = await Invoke(dialect, "x", ["anim.gif"]);

        Assert.DoesNotContain("不是 PNG、JPEG", result);
        Assert.Equal("image/gif", Assert.Single(dialect.LastRequest!.Images).MediaType);
    }

    [Theory]
    [InlineData("", null, "提示词不能为空")]
    [InlineData("x", "21:9", "不支持的宽高比")]
    public async Task InvalidArguments_ExplainThemselves(string prompt, string? ratio, string expected)
    {
        Assert.Contains(expected, await Invoke(Drawing(), prompt, aspectRatio: ratio));
    }

    [Fact]
    public async Task TooManyImages_IsRejected()
    {
        string[] images = Enumerable.Range(0, ImageRequest.MaxImages + 1).Select(i => $"{i}.png").ToArray();

        Assert.Contains($"单次最多 {ImageRequest.MaxImages}", await Invoke(Drawing(), "x", images));
    }

    //================= 点名模型 =================

    private static ModelDialect DrawingAll() =>
        new(_ => new ImageOutcome { Images = [new ImageOutput(TestImages.Png(8, 8), null)] });

    /// <summary>点名几家就各画一张：按点名的顺序叫，每家的图各自落盘，结果里分得清谁画的</summary>
    [Fact]
    public async Task NamedModels_EachDrawsItsOwnImage_InTheNamedOrder()
    {
        ModelDialect dialect = DrawingAll();

        string result = await Invoke(Service(dialect, Model("painter"), Model("artist")), "a fox",
            models: ["artist", "painter", "ARTIST"]); //大小写与重复都归一到一家

        Assert.Equal(["artist", "painter"], dialect.Calls);
        Assert.Equal(2, ImageGenerationTool.ParseSavedPaths(result).Count);
        Assert.Contains("由 artist 生成", result);
        Assert.Contains("由 painter 生成", result);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Draft, AgentOutputLayout.ImagesFolder)).Length);
    }

    /// <summary>点名了就不回退：它说这家用不了，也不能自己换一家再画一张（与画图窗口选谁就是谁同一条语义）</summary>
    [Fact]
    public async Task NamedModel_ThatCannotRun_DoesNotFallBack()
    {
        ModelDialect dialect = new(model => model.Name == "broken"
            ? ImageOutcome.Fail(EImageFailureKind.Unavailable, "cannot reach the service")
            : new ImageOutcome { Images = [new ImageOutput(TestImages.Png(8, 8), null)] });

        string result = await Invoke(Service(dialect, Model("broken"), Model("painter")), "a fox",
            models: ["broken"]);

        Assert.Equal(["broken"], dialect.Calls);
        Assert.Empty(ImageGenerationTool.ParseSavedPaths(result));
        Assert.Contains("图像生成不可用", result);
    }

    /// <summary>一家挂了不牵连别家：好的照给图，坏的只说它自己那一条</summary>
    [Fact]
    public async Task PartialFailure_KeepsTheWorkingModelsImage()
    {
        ModelDialect dialect = new(model => model.Name == "flaky"
            ? ImageOutcome.Fail(EImageFailureKind.MaybeCharged, "timed out")
            : new ImageOutcome { Images = [new ImageOutput(TestImages.Png(8, 8), null)] });

        string result = await Invoke(Service(dialect, Model("flaky"), Model("painter")), "a fox",
            models: ["flaky", "painter"]);

        Assert.Single(ImageGenerationTool.ParseSavedPaths(result));
        Assert.Contains("由 painter 生成", result);
        Assert.Contains("这几个没出成", result);
        Assert.Contains("不要自行重试", result);
    }

    /// <summary>名字写错就当场报并列出现有的：一家都不叫，不白花钱</summary>
    [Fact]
    public async Task UnknownModelNames_AreRejectedBeforeAnyCall()
    {
        ModelDialect dialect = DrawingAll();

        string result = await Invoke(Service(dialect, Model("painter")), "x", models: ["nope"]);

        Assert.Contains("没有这些生图模型：nope", result);
        Assert.Contains("painter", result);
        Assert.Contains("image.models", result);
        Assert.Empty(dialect.Calls);
    }

    [Fact]
    public async Task TooManyNamedModels_IsRejected()
    {
        string[] models = Enumerable.Range(0, ImageGenerationTool.MaxModels + 1).Select(i => $"m{i}").ToArray();

        string result = await Invoke(Service(DrawingAll(), Model("painter")), "x", models: models);

        Assert.Contains($"最多点名 {ImageGenerationTool.MaxModels}", result);
    }

    [Fact]
    public async Task MaybeCharged_TellsTheModelNotToRetry()
    {
        string result = await Invoke(new RecordingDialect(ImageOutcome.Fail(EImageFailureKind.MaybeCharged, "timed out")), "x");

        Assert.Contains("不要自行重试", result);
        Assert.Empty(ImageGenerationTool.ParseSavedPaths(result));
    }

    [Fact]
    public async Task Rejected_AsksForARevision()
    {
        string result = await Invoke(new RecordingDialect(ImageOutcome.Fail(EImageFailureKind.Rejected, "safety")), "x");

        Assert.Contains("先修订提示词", result);
    }

    [Fact]
    public void ImagesDescription_StatesTheSameLimitAsTheRequest()
    {
        // 特性参数里插不了 int 常量,描述只能写字面量:这里钉住两边不走样
        AIFunction tool = (AIFunction)ImageGenerationTool.Create(new AgentPathResolver(Workspace, Draft));

        // GetRawText 里非 ASCII 被序列化成 \uXXXX，直接对着原文断言中文匹配不到；解析后再取 description
        JsonNode? schema = JsonNode.Parse(tool.JsonSchema.GetRawText());
        string? imagesDescription = schema?["properties"]?["images"]?["description"]?.GetValue<string>();
        Assert.Contains($"最多 {ImageRequest.MaxImages} 张", imagesDescription);
    }

    [Theory]
    [InlineData("A cat, sitting on a mat!", "20261001-090807-a-cat-sitting-on-a-mat")]
    [InlineData("一只猫", "20261001-090807")]
    public void FileStem_KeepsAsciiWordsOnly(string prompt, string expected)
    {
        Assert.Equal(expected, ImageGenerationTool.BuildFileStem(prompt, new DateTime(2026, 10, 1, 9, 8, 7)));
    }

    private sealed class ProgressDialect(ImageProgress report) : IImageDialect
    {
        public Task<ImageOutcome> GenerateAsync(ImageModelInfo model, ImageRequest request,
            IProgress<ImageProgress>? progress, CancellationToken ct)
        {
            progress?.Report(report);
            return Task.FromResult(new ImageOutcome { Images = [new ImageOutput(TestImages.Png(8, 8), null)] });
        }
    }

    // 第一轮叫一次生图，第二轮收尾
    private sealed class CallingClient : IChatClient
    {
        private int _turn;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ChatMessage reply = _turn++ == 0
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-7", ImageGenerationTool.ToolName,
                    new Dictionary<string, object?> { ["prompt"] = "a fox" })])
                : new ChatMessage(ChatRole.Assistant, "done");
            return Task.FromResult(new ChatResponse(reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Progress_ReachesSinkWithCallId_WithoutPreview()
    {
        Directory.CreateDirectory(Workspace);
        ImageModelInfo model = new() { Name = "painter", Endpoint = "https://example.com/v1", ModelId = "x" };
        ProgressDialect dialect = new(new ImageProgress(EImageStage.Generating, 3, 8, [1, 2, 3]));
        ImageGenerationService service = new(() => [model], _ => dialect, (_, _) => throw new InvalidOperationException());
        List<(string CallId, ImageProgress Progress)> reports = [];
        AITool tool = ImageGenerationTool.Create(new AgentPathResolver(Workspace, Draft), service,
            (callId, progress) => reports.Add((callId, progress)));

        using FunctionInvokingChatClient client = new(new CallingClient());
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "draw")], new ChatOptions { Tools = [tool] },
            TestContext.Current.CancellationToken);

        (string callId, ImageProgress progress) = Assert.Single(reports);
        Assert.Equal("call-7", callId);
        Assert.Equal(new ImageProgress(EImageStage.Generating, 3, 8), progress);
    }

    /// <summary>生图扩展能不能用随「配没配生图模型」变：配了第一个模型就该重建，普通角色不装工具、不入账</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Facts_TrackConfiguredImageModels_ForAgentsOnly(bool isAgent, bool configured, bool expected)
    {
        CharacterData character = new() { CharacterId = "a", IsAgent = isAgent };
        AgentAssemblyFacts facts = AgentAssemblyFacts.Capture(character,
            new AgentAssemblyInputs
            {
                Permission = EAgentPermissionMode.AutoEdit, ImageModelsConfigured = configured,
            });

        Assert.Equal(expected, facts.ImageModelsConfigured);
    }
}
