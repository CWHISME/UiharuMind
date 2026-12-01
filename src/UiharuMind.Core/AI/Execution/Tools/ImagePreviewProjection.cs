using System.Text;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.Core.Utils;

namespace UiharuMind.Core.AI.Execution;

/// <summary>
/// 把 Read 看图结果里的预览图投影成一条 user 消息，插在那一串 tool 消息之后（ADR 0053）。
/// 只改发出去的那份，历史不动——于是渲染、裁剪、编辑重试、删除闭包都不必认识一种新消息。
/// 哪些调用算看图只认 Read 调用的结果：结果里的 Attached 行是看图时写下的事实，升级前的老结果
/// 靠 Preview 行兜底。工具名这一层约束不能省——纯文本标记任何其他工具都能伪造（ADR 0073）。
/// 判定不读磁盘、不随原图增删翻转，前缀缓存因此稳定。token 估算同一口径。
///
/// 模型自己看不了图时投影照发，只是把图换成占位文本：那几轮助手回复是"看着图"说的，
/// 图整条不发，历史里就只剩它自说自话（见 <see cref="Project"/> 的 <c>attachImages</c>）。
/// </summary>
public static class ImagePreviewProjection
{
    /// <summary>
    /// 投影一次请求的消息
    /// </summary>
    /// <param name="messages">将要发出的消息（历史 + 本轮）</param>
    /// <param name="resolver">解析预览路径（草稿目录简写）</param>
    /// <param name="attachImages">是否真的附图；false 时逐张写成占位文本</param>
    /// <returns>投影后的消息；没有看图结果时原样返回同一实例</returns>
    public static IReadOnlyList<ChatMessage> Project(IReadOnlyList<ChatMessage> messages, AgentPathResolver resolver,
        bool attachImages = true)
    {
        HashSet<string> readCalls = ReadCallIdsIn(messages);
        // 标记还不够：伪造的 Preview 行指向草稿目录外时，一圈下来一张图也不会投影，
        // 那就原样返回同一实例（否则白造一份列表，调用方还要为它做一次拷贝）
        bool anyOwnPreview = messages
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Where(r => IsViewResult(r, readCalls))
            .SelectMany(r => ImagePreview.ParsePreviewPaths(ImagePreview.ResultText(r)))
            .Any(p => ImagePreview.IsOwnPreview(p, resolver));
        if (!anyOwnPreview) return messages;

        List<ChatMessage> projected = new(messages.Count + 1);
        List<string> pending = new();
        for (int i = 0; i < messages.Count; i++)
        {
            ChatMessage message = messages[i];
            projected.Add(message);
            if (message.Role != ChatRole.Tool) continue;

            pending.AddRange(PreviewsIn(message, readCalls, resolver));

            // 一个回复的多个工具结果必须连在一起，图只能插在整串之后
            bool runEnds = i == messages.Count - 1 || messages[i + 1].Role != ChatRole.Tool;
            if (!runEnds || pending.Count == 0) continue;

            projected.Add(BuildImageMessage(pending, resolver, attachImages));
            pending.Clear();
        }

        return projected;
    }

    /// <summary>
    /// 一组消息投影出去会多带几张图、按多少 token 计。压缩在投影之前跑，看不见这些字节，靠它补上；
    /// 尺寸取工具结果里记下的预览尺寸，没记（老结果）按该口径的上界
    /// </summary>
    /// <param name="messages">消息（一个压缩组）</param>
    /// <param name="pricing">按哪种口径数图片；null 用默认口径</param>
    /// <returns>张数与 token 数</returns>
    public static (int Count, long Tokens) EstimateProjectedImages(IReadOnlyList<ChatMessage> messages,
        ImageTokenPricing? pricing = null)
    {
        pricing ??= ImageTokenPricing.Default;
        HashSet<string> readCalls = ReadCallIdsIn(messages);
        List<ImagePreview.PreviewEntry> previews = messages
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Where(r => IsViewResult(r, readCalls))
            .SelectMany(r => ImagePreview.ParsePreviews(ImagePreview.ResultText(r)))
            .ToList();
        if (previews.Count == 0) return (0, 0);
        long tokens = previews.Sum(p => (long)(p.Width > 0
            ? pricing.Estimate(p.Width, p.Height)
            : pricing.MaxTokens));
        return (previews.Count, tokens);
    }

    // 工具名是纯内存约束：文本标记任何其他工具（Shell/MCP/子代理回执）都能仿造，缺了这道门
    // 就能靠一段话把本地任意文件投影给模型（ADR 0073）
    private static HashSet<string> ReadCallIdsIn(IReadOnlyList<ChatMessage> messages) => messages
        .Where(m => m.Role == ChatRole.Assistant)
        .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
        .Where(c => c.Name == FileToolNames.Read)
        .Select(c => c.CallId)
        .ToHashSet();

    private static bool IsViewResult(FunctionResultContent result, IReadOnlySet<string> readCalls)
    {
        if (!readCalls.Contains(result.CallId)) return false;
        string? text = ImagePreview.ResultText(result);
        return ImagePreview.HasAttachedMarker(text) || ImagePreview.IsLegacyViewResult(text);
    }

    private static IEnumerable<string> PreviewsIn(ChatMessage toolMessage,
        IReadOnlySet<string> readCalls, AgentPathResolver resolver) => toolMessage
        .Contents.OfType<FunctionResultContent>()
        .Where(r => IsViewResult(r, readCalls))
        .SelectMany(r => ImagePreview.ParsePreviewPaths(ImagePreview.ResultText(r)))
        // 标记只证明这条结果出自看图分支；路径还得是我们自己烘的预览，挡住结果文本里伪造的裸行
        .Where(p => ImagePreview.IsOwnPreview(p, resolver));

    private static ChatMessage BuildImageMessage(List<string> previews, AgentPathResolver resolver, bool attachImages)
    {
        StringBuilder text = new(attachImages ? "[Images attached by Read]" : "[Images read by Read]");
        List<AIContent> images = new();
        foreach (string preview in previews)
        {
            bool resolved = resolver.TryResolve(preview, out string full);
            // 看不了图也要占住这一条：那几轮助手回复说的是"我看到了图"，消息整条消失会让它无源可依。
            // 带上路径，模型还能把图转给 AnalyzeImage。文案与内联附件的降级共用一处
            // （<see cref="ImagePlaceholder"/>）
            if (!attachImages)
            {
                text.Append('\n').Append(ImagePlaceholder.Omitted(1, resolved ? full : preview));
                continue;
            }

            if (resolved && File.Exists(full))
            {
                byte[] bytes = File.ReadAllBytes(full);
                string mediaType = ImageFormats.Sniff(bytes) ?? ImageFormats.MediaTypeFromPath(full, "image/png");
                images.Add(new DataContent(bytes, mediaType));
            }
            else
            {
                text.Append("\n[Image no longer available: ").Append(preview).Append(']');
            }
        }

        // 只放一个文本块：部分 OpenAI 兼容网关遇到多个文本块会 400
        return new ChatMessage(ChatRole.User, [new TextContent(text.ToString()), .. images]);
    }

}

/// <summary>
/// 挂在最内层（压缩之后）的投影客户端：工具组被折叠，结果没了，图也就跟着不发
/// </summary>
/// <param name="innerClient">下游客户端</param>
/// <param name="resolver">解析预览路径</param>
/// <param name="attachImages">
/// 此刻这一发要不要真的附图（每次请求现问）。模型看不了图时只发占位。
/// <b>不能固化在装配期</b>：装配读到的模型会与真正发请求的那个分叉，
/// 而这一层在最里层，它现造的字节不会再经过外层的降级（见 <see cref="ServingModelFacts"/>）
/// </param>
internal sealed class ImagePreviewProjectingChatClient(IChatClient innerClient, AgentPathResolver resolver,
    Func<bool> attachImages)
    : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(ImagePreviewProjection.Project(messages.ToList(), resolver, attachImages()), options,
            cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(ImagePreviewProjection.Project(messages.ToList(), resolver, attachImages()),
            options, cancellationToken);
}
