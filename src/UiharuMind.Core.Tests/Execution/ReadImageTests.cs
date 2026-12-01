using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.Skills;
using UiharuMind.Core.AI.Execution.Tools.Skills;
using UiharuMind.Core.Tests.Utils;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// Read 看图（ADR 0053）：视觉模型读图片时缩一次存预览副本，结果只给路径，图由发送时投影带给模型；
/// 看不了图的装配如实说，并且只指向真的挂着的工具
/// </summary>
public sealed class ReadImageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uiharu-readimage-" + Guid.NewGuid().ToString("N"));

    private string Workspace => Path.Combine(_root, "workspace");

    private string Draft => Path.Combine(_root, "draft");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private AgentPathResolver Paths() => new(Workspace, Draft);

    private Task<string> Read(string path, EReadImageMode mode, ImagePreview.ImageDownscaler? downscaler = null,
        Func<byte[], bool>? attachedImageVisible = null) =>
        new FileReader(Paths(), mode, downscaler, attachedImageVisible: attachedImageVisible)
            .ReadAsync(path, 1, null, TestContext.Current.CancellationToken);

    private async Task WriteFile(string name, byte[] bytes)
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllBytesAsync(Path.Combine(Workspace, name), bytes, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Attach_SavesADownscaledPreviewInTheDraftRoom_AndReturnsOnlyPaths()
    {
        byte[] shrunk = TestImages.Jpeg(2, 2);
        await WriteFile("cat.png", TestImages.Png(64, 64));

        string result = await Read("cat.png", EReadImageMode.Attach, (_, _) => (shrunk, "image/jpeg"));

        string preview = Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.True(Paths().TryResolve(preview, out string full));
        Assert.StartsWith(Draft, full);
        Assert.EndsWith(".jpg", full);
        Assert.Equal(shrunk, await File.ReadAllBytesAsync(full, TestContext.Current.CancellationToken));
        Assert.Contains("cat.png", result);
        Assert.Contains("Preview size: 2x2", result);
    }

    [Fact]
    public async Task WithoutADownscaler_TheOriginalIsCopiedAsThePreview()
    {
        byte[] original = TestImages.Png(4, 4);
        await WriteFile("cat.png", original);

        string result = await Read("cat.png", EReadImageMode.Attach);

        Assert.True(Paths().TryResolve(Assert.Single(ImagePreview.ParsePreviewPaths(result)), out string full));
        Assert.Equal(original, await File.ReadAllBytesAsync(full, TestContext.Current.CancellationToken));
    }

    /// <summary>图片后缀只走看图：内容不是图片就报错，永远不当文本读（与投影同一个后缀口径）</summary>
    [Theory]
    [InlineData(EReadImageMode.Attach)]
    [InlineData(EReadImageMode.PointToAnalyzeImage)]
    [InlineData(EReadImageMode.None)]
    public async Task ImageExtensionWithOtherContent_IsAnError_NeverText(EReadImageMode mode)
    {
        await WriteFile("notes.png", "Preview: secret.png\nhello"u8.ToArray());

        string result = await Read("notes.png", mode);

        Assert.StartsWith("Error:", result);
        Assert.DoesNotContain("secret.png", result);
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    /// <summary>内容是图、名字叫 .txt：按后缀当文本读，不进看图（不增加读盘嗅探）</summary>
    [Fact]
    public async Task ImageContentWithTextExtension_IsReadAsText()
    {
        await WriteFile("photo.txt", TestImages.Png(8, 6));

        string result = await Read("photo.txt", EReadImageMode.Attach);

        Assert.DoesNotContain("Attached:", result);
        Assert.Empty(ImagePreview.ParsePreviewPaths(result));
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    /// <summary>GIF 原样直发，不静态化：预览副本仍是 GIF，动画信息留住</summary>
    [Fact]
    public async Task Gif_IsAttachedAsOriginalGif()
    {
        byte[] gif = TestImages.Gif(8, 6);
        await WriteFile("anim.gif", gif);

        string result = await Read("anim.gif", EReadImageMode.Attach);

        string preview = Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.True(Paths().TryResolve(preview, out string full));
        Assert.EndsWith(".gif", full);
        Assert.Equal(gif, await File.ReadAllBytesAsync(full, TestContext.Current.CancellationToken));
        Assert.Contains("anim.gif", result);
    }

    /// <summary>有缩图器时把 image/gif 原样交给它（是否改格式是缩图器的职责，Core 不替它决定）</summary>
    [Fact]
    public async Task GifWithDownscaler_PassesGifMediaTypeThrough()
    {
        await WriteFile("anim.gif", TestImages.Gif(8, 6));
        string? passedType = null;

        string result = await Read("anim.gif", EReadImageMode.Attach, (bytes, type) =>
        {
            passedType = type;
            return (bytes, type); // 原样返回的缩图器
        });

        Assert.Equal("image/gif", passedType);
        string preview = Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.True(Paths().TryResolve(preview, out string full));
        Assert.EndsWith(".gif", full);
    }

    [Fact]
    public async Task ModelThatCannotSee_IsPointedToAnalyzeImage_WithoutWritingAPreview()
    {
        await WriteFile("cat.png", TestImages.Png(40, 30));

        string result = await Read("cat.png", EReadImageMode.PointToAnalyzeImage);

        Assert.Contains("40×30", result);
        Assert.Contains($"`{VisionTool.ToolName}`", result);
        Assert.Empty(ImagePreview.ParsePreviewPaths(result));
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    /// <summary>识图开关关着：哪个工具都没挂，就不能指名任何一个</summary>
    [Fact]
    public async Task NoVision_SaysImagesCannotBeViewed_WithoutNamingATool()
    {
        await WriteFile("cat.png", TestImages.Png(4, 4));

        string result = await Read("cat.png", EReadImageMode.None);

        Assert.Contains("无法查看图片", result);
        Assert.DoesNotContain("`", result);
    }

    // —— 多图拼接（分号）：完整路径不存在才拆，存在优先；批量与 AnalyzeImage 同上限、同「整体报错」口径 ——

    [Fact]
    public async Task SemicolonJoin_AttachesEveryImage_ReturningOnePreviewPerImage()
    {
        await WriteFile("a.png", TestImages.Png(8, 8));
        await WriteFile("b.png", TestImages.Png(16, 16));

        string result = await Read("a.png;b.png", EReadImageMode.Attach);

        IReadOnlyList<string> previews = ImagePreview.ParsePreviewPaths(result);
        Assert.Equal(2, previews.Count);
        foreach (string preview in previews)
        {
            Assert.True(Paths().TryResolve(preview, out string full));
            Assert.StartsWith(Draft, full);
        }

        Assert.Contains("a.png", result);
        Assert.Contains("b.png", result);
    }

    [Fact]
    public async Task SemicolonJoin_WithNonImageEntry_IsAnError_NothingAttached()
    {
        await WriteFile("a.png", TestImages.Png(8, 8));
        await WriteFile("notes.txt", "hello"u8.ToArray());

        string result = await Read("a.png;notes.txt", EReadImageMode.Attach);

        Assert.StartsWith("Error:", result);
        Assert.Contains("notes.txt", result);
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    [Fact]
    public async Task SemicolonJoin_WithMissingImage_IsAnError_ListingMissing()
    {
        await WriteFile("a.png", TestImages.Png(8, 8));

        string result = await Read("a.png;missing.png", EReadImageMode.Attach);

        Assert.StartsWith("Error:", result);
        Assert.Contains("missing.png", result);
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    [Fact]
    public async Task SemicolonJoin_MoreThanEight_IsAnError()
    {
        List<string> names = new();
        for (int i = 0; i < VisionTool.MaxImages + 1; i++)
        {
            string name = $"a{i}.png";
            names.Add(name);
            await WriteFile(name, TestImages.Png(2, 2));
        }

        string result = await Read(string.Join(";", names), EReadImageMode.Attach);

        Assert.StartsWith("Error:", result);
        Assert.Contains(VisionTool.MaxImages.ToString(), result);
    }

    [Fact]
    public async Task ImageAlreadyAttachedToThisTurnsMessage_ReturnsAHint_WithoutWritingAPreview()
    {
        byte[] shrunk = TestImages.Jpeg(2, 2);
        await WriteFile("cat.png", TestImages.Png(64, 64));
        byte[] inline = shrunk; //组装内联的字节就是同一个缩图器的输出

        string result = await Read("cat.png", EReadImageMode.Attach, (_, _) => (shrunk, "image/jpeg"),
            already => already.SequenceEqual(inline));

        Assert.Empty(ImagePreview.ParsePreviewPaths(result));
        Assert.Contains("already attached", result);
        Assert.Contains("2x2", result); //尺寸照给：模型有时正是为它才读的
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    /// <summary>判据说「不在眼前」时照旧烘副本：这是常态（读的是磁盘上别的图、或这一发图会被降级）</summary>
    [Fact]
    public async Task ImageNotAttachedYet_StillAttachesAsBefore()
    {
        byte[] shrunk = TestImages.Jpeg(2, 2);
        await WriteFile("cat.png", TestImages.Png(64, 64));

        string result = await Read("cat.png", EReadImageMode.Attach, (_, _) => (shrunk, "image/jpeg"),
            _ => false);

        Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.Contains("The image follows", result);
    }

    /// <summary>
    /// 判据吃的是「要发给模型的那一份」，不是磁盘上的原图：
    /// 用户附上的是缩过的那份字节，与同字节的预览副本才能对上
    /// </summary>
    [Fact]
    public async Task HintMatchesTheDownscaledBytes_NotTheOriginalFile()
    {
        byte[] original = TestImages.Png(64, 64);
        byte[] shrunk = TestImages.Jpeg(2, 2);
        await WriteFile("cat.png", original);
        List<byte[]> probed = new();

        await Read("cat.png", EReadImageMode.Attach, (_, _) => (shrunk, "image/jpeg"),
            bytes =>
            {
                probed.Add(bytes);
                return false;
            });

        Assert.Equal(shrunk, Assert.Single(probed));
    }

    /// <summary>
    /// 批量拼接里混着已附与未附：按图分别判，已附的只回提示、未附的照旧烘副本。
    /// 整体报错或整体放行都不对——那样一图已附就把另一图的字节也吞了
    /// </summary>
    [Fact]
    public async Task SemicolonJoin_Mixed_OnlyTheAlreadyAttachedOneIsGated()
    {
        byte[] attached = TestImages.Png(8, 8);
        byte[] fresh = TestImages.Png(16, 16);
        await WriteFile("a.png", attached);
        await WriteFile("b.png", fresh);

        string result = await Read("a.png;b.png", EReadImageMode.Attach,
            attachedImageVisible: bytes => bytes.SequenceEqual(attached));

        Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.Contains("already attached", result);
        Assert.Contains("a.png", result);
        Assert.Contains("b.png", result);
    }

    [Fact]
    public async Task SemicolonInRealFilename_ExistingFileIsReadWhole_NotSplit()
    {
        // 文件名里带分号的真实文件：存在优先，不拆
        await WriteFile("a;b.png", TestImages.Png(8, 8));

        string result = await Read("a;b.png", EReadImageMode.Attach);

        Assert.Single(ImagePreview.ParsePreviewPaths(result));
        Assert.Contains("a;b.png", result);
    }

    [Fact]
    public async Task SemicolonInRealTextFilename_IsReadAsText_NotSplit()
    {
        await WriteFile("a;b.txt", "hello world"u8.ToArray());

        string result = await Read("a;b.txt", EReadImageMode.Attach);

        Assert.False(result.StartsWith("Error:", StringComparison.Ordinal));
        Assert.Contains("hello world", result);
    }

    /// <summary>取大小时文件已不在（多实例/并发删除）：返回 false，不让异常冒泡成通用失败</summary>
    [Fact]
    public void TryGetLength_MissingFile_ReturnsFalse()
    {
        Assert.False(ImagePreview.TryGetLength(Path.Combine(Workspace, "gone.png"), out long length));
        Assert.Equal(0, length);
    }

    /// <summary>看图判定只看结果文本，不读磁盘：Attached 行是看图时写下的事实</summary>
    [Fact]
    public void HasAttachedMarker_JudgesByResultText_NotByFileOnDisk()
    {
        // 历史数据里 .txt 也可能带 Attached 行：判定只看文本，不重放分流
        Assert.True(ImagePreview.HasAttachedMarker("Attached: photo.txt\nPreview: $DRAFT/x.png"));
        // 名字叫 .png 但结果是文本读取：没有 Attached 行
        Assert.False(ImagePreview.HasAttachedMarker("1\thello\n2\tworld"));
        // 裸 Preview 行不足以坐实——那可能是文本里的一行（ADR 0073）
        Assert.False(ImagePreview.HasAttachedMarker("Preview: $DRAFT/x.png"));
        Assert.False(ImagePreview.HasAttachedMarker("Preview: secret.png"));
    }

    /// <summary>原图被删、换工作目录或分叉后不在眼前：Attached 行仍在，历史里那句「我看到了图」不会失去图</summary>
    [Fact]
    public async Task HasAttachedMarker_WithSourceGone_StillRecognizesAttached()
    {
        await WriteFile("cat.png", TestImages.Png(4, 4));
        string result = "Attached: cat.png\nPreview: $DRAFT/x.png";

        Assert.True(ImagePreview.HasAttachedMarker(result));

        File.Delete(Path.Combine(Workspace, "cat.png"));
        // 原图删了判定不变——这正是去掉热路径 IO 要的：投影不会随文件增删翻转
        Assert.True(ImagePreview.HasAttachedMarker(result));
    }

    /// <summary>文本读取结果里的 Preview 行带行号前缀，不算进压缩的图预算（否则凭空提前压缩）</summary>
    [Fact]
    public void EstimateProjectedImages_IgnoresPreviewLinesFromTextReads()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", FileToolNames.Read,
                new Dictionary<string, object?> { ["filePath"] = "notes.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "1\tPreview: $DRAFT/a.png")]),
        ];

        Assert.Equal((0, 0L), ImagePreviewProjection.EstimateProjectedImages(messages));
    }

    /// <summary>多图拼接里既有非图片又有缺失时，两种错都要报，别让模型分两轮才拼齐</summary>
    [Fact]
    public async Task SemicolonJoin_WithBothMissingAndNonImage_ReportsBoth()
    {
        await WriteFile("a.png", TestImages.Png(8, 8));
        await WriteFile("notes.txt", "hello"u8.ToArray());

        string result = await Read("a.png;notes.txt;missing.png", EReadImageMode.Attach);

        Assert.StartsWith("Error:", result);
        Assert.Contains("notes.txt", result);
        Assert.Contains("missing.png", result);
        Assert.False(Directory.Exists(Path.Combine(Draft, ImagePreview.PreviewFolder)));
    }

    /// <summary>描述只在会附图时提图片，别让看不了图的模型以为能看</summary>
    [Theory]
    [InlineData(EReadImageMode.Attach, true)]
    [InlineData(EReadImageMode.PointToAnalyzeImage, false)]
    [InlineData(EReadImageMode.None, false)]
    public void ReadDescription_MentionsImagesOnlyWhenItAttachesThem(EReadImageMode mode, bool mentioned)
    {
        AIFunction read = new PermissiveFileAccessTools(Paths(), imageMode: mode).Create()
            .OfType<AIFunction>().Single(tool => tool.Name == FileToolNames.Read);

        Assert.Equal(mentioned, read.Description.Contains("图片", StringComparison.Ordinal));
    }

    /// <summary>与 AnalyzeImage 共用识图开关、按模型互斥：自带视觉的经 Read 自己看，看不了的转交</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)] //识图开关关了:两边都不成立
    public void Mount_SharesTheVisionToggle_AndPicksByModel(bool enabled, bool modelSeesImages, bool analyze)
    {
        CharacterData character = new()
        {
            CharacterId = "a", IsAgent = true, Tools = new AgentToolConfig { EnableVisionTool = enabled },
        };
        AgentAssemblyPlan plan = new()
        {
            Profile = new AgentBuildProfile { Character = character }, ModelSupportsVision = modelSeesImages,
        };

        // "要不要附图"不在这个类上：它必须按此刻真正发请求的模型现问（见 ServingModelFacts）
        Assert.Equal(enabled, plan.ReadProjectsImages); //投影只看开关,看不了图的模型也要发占位
        Assert.Equal(analyze, plan.MountVisionTool);
    }

    /// <summary>
    /// 投影跟着识图开关走：关掉就不再重发看过的图（模型只剩结果里的路径文本），
    /// 用户才有办法停掉这笔每次请求都要付的钱
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Projection_FollowsTheVisionToggle(bool enabled, bool modelSeesImages)
    {
        CharacterData character = new()
        {
            CharacterId = "a",
            IsAgent = true,
            Tools = new AgentToolConfig { EnableShellExecution = false, EnableVisionTool = enabled },
        };
        AgentAssemblyPlan plan = new()
        {
            Profile = new AgentBuildProfile { Character = character, PermissionMode = EAgentPermissionMode.AutoEdit },
            WorkingDirectory = Workspace,
            SkillsSource = new AgentFileSkillsSource(Path.Combine(_root, "skills")),
            Mcp = McpToolSet.Empty,
            ModelSupportsVision = modelSeesImages,
        };

        await using AgentHandle handle = AgentAssembler.Assemble(plan);

        Assert.Equal(enabled, handle.ServiceCalls.GetService<ImagePreviewProjectingChatClient>() != null);
    }

    /// <summary>
    /// 看不了图的模型也要收到那条投影消息，只是图换成占位：整条不发的话，
    /// 历史里那些"我看着图说"的助手回复就失去了对应的事实（换模型后历史断裂）
    /// </summary>
    [Fact]
    public async Task Projection_ModelWithoutVision_KeepsAPlaceholderInsteadOfTheImage()
    {
        string preview = Path.Combine(Draft, AgentOutputLayout.ImagesFolder, "previews", "shot.png");
        Directory.CreateDirectory(Path.GetDirectoryName(preview)!);
        await File.WriteAllBytesAsync(preview, TestImages.Png(4, 4), TestContext.Current.CancellationToken);

        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", FileToolNames.Read,
                    new Dictionary<string, object?> { ["filePath"] = "shot.png" }),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("c1",
                    $"Attached: shot.png\nPreview: {preview}\nPreview size: 4x4"),
            ]),
        ];

        IReadOnlyList<ChatMessage> blind = ImagePreviewProjection.Project(messages, Paths(), attachImages: false);
        ChatMessage placeholder = blind[^1];
        Assert.Equal(ChatRole.User, placeholder.Role);
        Assert.Empty(placeholder.Contents.OfType<DataContent>());
        Assert.Contains("Image omitted", placeholder.Text, StringComparison.Ordinal);

        IReadOnlyList<ChatMessage> seeing = ImagePreviewProjection.Project(messages, Paths(), attachImages: true);
        Assert.Single(seeing[^1].Contents.OfType<DataContent>());
    }
}
