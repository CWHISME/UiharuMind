using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.Tests.Utils;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 钉死图片 token 的修正。框架把非文本内容一律按「字节数 / 4」估，一张 150KB 的截图会被
/// 算成 3.7 万 token——虚高二三十倍，后果是压缩被凭空提前触发去砍真实对话。
///
/// 这里同时钉住三件事：修正后的量级对得上真实计价、非图片内容不受影响、
/// 以及每组修正值非负——最后一条是承重的：截断策略靠「排除一组再重问一次条件」收敛，
/// 一旦某组修正后为负，排除它反而让总数变大，截断就永远停不下来。
/// </summary>
public class HistoryCompactionImageTokenTests
{
    private const string ImageType = "image/png";

    private static FunctionCallContent ImageRead(string callId) =>
        new(callId, FileToolNames.Read, new Dictionary<string, object?> { ["filePath"] = "cat.png" });

    [Fact]
    public void PerImageCeiling_IsDerivedFromMaxEdge()
    {
        //上界必须是从长边上限推出来的,不能是另写一个字面量:改了尺寸而计价没跟上就会低估。
        //它按**发送**尺寸推(认不出的服务商可能不缩图、按像素收),Anthropic 那一族另有 1568 的口径
        Assert.Equal(InlineImageLimits.SendEdge * InlineImageLimits.SendEdge / InlineImageLimits.TokenDivisor,
            InlineImageLimits.MaxTokensPerImage);
        Assert.Equal(InlineImageLimits.MaxEdge * InlineImageLimits.MaxEdge / 750,
            ImageTokenPricing.Anthropic.MaxTokens);
    }

    [Fact]
    public void GroupWithoutImages_KeepsFrameworkCount()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "没有图片的一条消息")];

        //不含图片时不作任何假设,原样采用框架的数
        Assert.Equal(1234, HistoryCompaction.CorrectedGroupTokens(4936, 1234, messages));
    }

    [Fact]
    public void GroupWithImage_CollapsesToCeilingInsteadOfBytesOverFour()
    {
        const int imageBytes = 150 * 1024;
        List<ChatMessage> messages = [ImageMessage("看看这张", imageBytes)];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        long corrected = HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages);

        //框架估成 3.8 万,修正后是「正文字节/4 + 一张图的上界」
        Assert.True(groupTokens > 38_000, $"框架的估算应当虚高,实际 {groupTokens}");
        Assert.Equal(InlineImageLimits.MaxTokensPerImage + TextBytesOf("看看这张") / 4, corrected);
        Assert.True(corrected < groupTokens / 8, "修正后应当降一个量级");
    }

    /// <summary>Read 看的图在发送时才投影进请求（ADR 0053），压缩看不见字节，只能按预览行数补上界</summary>
    [Fact]
    public void ImageReads_CountTheirProjectedImages()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [ImageRead("c1")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Attached: cat.png\nPreview: $DRAFT/a.png\nPreview: $DRAFT/b.png")]),
        ];

        Assert.Equal(100 + 2L * InlineImageLimits.MaxTokensPerImage,
            HistoryCompaction.CorrectedGroupTokens(400, 100, messages));
    }

    [Fact]
    public void MultipleImages_CountOncePerImage()
    {
        const int imageBytes = 100 * 1024;
        List<ChatMessage> messages =
        [
            ImageMessage("三张图", imageBytes, imageBytes, imageBytes),
        ];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        long corrected = HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages);

        Assert.Equal(3 * InlineImageLimits.MaxTokensPerImage + TextBytesOf("三张图") / 4, corrected);
    }

    /// <summary>
    /// 读得出尺寸就按这张图自己的像素计（仍是最贵的「宽 × 高 / 750」口径）：一张 256 见方的头像
    /// 按 1568 见方的上限算是虚高三十多倍，状态栏与交接都被它拖着提前
    /// </summary>
    [Fact]
    public void ImagesOfKnownSize_CountTheirOwnPixels_CappedAtTheCeiling()
    {
        Assert.Equal(88, ImageTokenPricing.Default.Estimate(256, 256)); //256*256/750 向上取整
        Assert.Equal(InlineImageLimits.MaxTokensPerImage, ImageTokenPricing.Default.Estimate(4000, 4000));
        //Anthropic 那一族超过 1568 由服务端自己缩,所以按 1568 推
        Assert.Equal(InlineImageLimits.MaxEdge * 784 / 750 + 1,
            ImageTokenPricing.Anthropic.Estimate(3136, 1568)); //等比缩到 1568x784

        List<ChatMessage> messages = [new(ChatRole.User, [new DataContent(TestImages.Png(256, 256), ImageType)])];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        Assert.Equal(88, HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages));
    }

    [Fact]
    public void ImageReads_UseThePreviewSizeTheToolRecorded()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [ImageRead("c1")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1",
                "Attached: cat.png\nPreview: $DRAFT/a.png\nPreview size: 256x256\nPreview: $DRAFT/b.png")]),
        ];

        //第二张没记尺寸(老结果):按上限
        Assert.Equal(100 + 88 + (long)InlineImageLimits.MaxTokensPerImage,
            HistoryCompaction.CorrectedGroupTokens(400, 100, messages));
    }

    [Fact]
    public void NonImageAttachments_AreLeftToTheFramework()
    {
        //只有图片有「按像素计价」这个可证的上界;别的二进制附件仍按框架的字节估算走
        List<ChatMessage> messages =
        [
            new(ChatRole.User, [new DataContent(new byte[50 * 1024], "application/pdf")]),
        ];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        Assert.Equal(groupTokens, HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages));
    }

    [Fact]
    public void CorrectedGroup_IsNeverNegative()
    {
        //整组几乎全是图片字节的极端情况:修正值仍须为正,否则排除该组会让总数变大,截断停不下来
        List<ChatMessage> messages = [new(ChatRole.User, [new DataContent(new byte[2 * 1024 * 1024], ImageType)])];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        Assert.True(HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages) > 0);
    }

    [Fact]
    public void DeepSeek_ChargesItsFlatCeiling_NotTheMostExpensiveSide()
    {
        const int imageBytes = 150 * 1024;
        List<ChatMessage> messages = [ImageMessage("看看这张", imageBytes)];
        (int groupBytes, int groupTokens) = FrameworkCountsOf(messages);

        long corrected = HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages,
            ImageTokenPricing.DeepSeek);

        Assert.Equal(1024 + TextBytesOf("看看这张") / 4, corrected);
        Assert.True(corrected < HistoryCompaction.CorrectedGroupTokens(groupBytes, groupTokens, messages),
            "DeepSeek 的口径必须低于默认那个「最贵一家」");
    }

    /// <summary>投影的预览图同样按这一发的口径计，不能一半按 1024、一半按 3278</summary>
    [Fact]
    public void DeepSeek_PricesProjectedPreviewsAtItsCeiling()
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [ImageRead("c1")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Attached: cat.png\nPreview: $DRAFT/a.png\nPreview: $DRAFT/b.png")]),
        ];

        Assert.Equal(100 + 2L * 1024,
            HistoryCompaction.CorrectedGroupTokens(400, 100, messages, ImageTokenPricing.DeepSeek));
    }

    /// <summary>
    /// 按框架的口径算出一组消息的字节数与 token 数
    /// （<c>CompactionMessageIndex.CreateGroup</c>：无 tokenizer 时是「整组字节 ÷ 4」除一次）
    /// </summary>
    /// <param name="messages">消息</param>
    /// <returns>字节数与 token 数</returns>
    private static (int Bytes, int Tokens) FrameworkCountsOf(IReadOnlyList<ChatMessage> messages)
    {
        int bytes = 0;
        foreach (ChatMessage message in messages)
        {
            foreach (AIContent content in message.Contents)
            {
                bytes += content switch
                {
                    DataContent data => data.Data.Length + TextBytesOf(data.MediaType),
                    TextContent text => TextBytesOf(text.Text),
                    _ => 0,
                };
            }
        }

        return (bytes, bytes / 4);
    }

    private static int TextBytesOf(string? value)
    {
        return string.IsNullOrEmpty(value) ? 0 : System.Text.Encoding.UTF8.GetByteCount(value);
    }

    private static ChatMessage ImageMessage(string text, params int[] imageSizes)
    {
        List<AIContent> contents = [new TextContent(text)];
        foreach (int size in imageSizes) contents.Add(new DataContent(new byte[size], ImageType));
        return new ChatMessage(ChatRole.User, contents);
    }
}
