/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System;
using UiharuMind.Shared.Services;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Core.Core.Utils;

using UiharuMind.Shared.WindowManagement;
namespace UiharuMind.Features.Conversation.Composer;

/// <summary>
/// 输入框上方的附件盘：待发附件的集合与增删预览，以及「这些附件怎么变成一条用户消息」。
///
/// 会话以 <see cref="Func{TResult}"/> 取而不是构造时吃一个 <see cref="ChatSession"/>：
/// 首轮发送时会话还不存在（懒建的会话要到 RunTurnAsync 内部才建），而附件解析发生在那之前。
/// 详见 <see cref="FlushOwnedFiles"/>。
/// </summary>
public partial class AttachmentTrayViewData : ObservableObject
{
    private readonly IAttachmentTrayHost _host;
    private readonly List<string> _pendingOwnedFiles = new();

    /// <summary>附件集合(文件路径或内存字节),由输入框上方区域展示</summary>
    public ObservableCollection<ConversationAttachment> Attachments { get; } = new();

    /// <param name="host">会话与形态的来源</param>
    public AttachmentTrayViewData(IAttachmentTrayHost host)
    {
        _host = host;
        // 加图/删图都会翻转警示,集合自己报就够;模型与角色变了要外部叫一声(见 NotifyVisionStateChanged)
        Attachments.CollectionChanged += (_, _) => NotifyVisionStateChanged();
    }

    /// <summary>
    /// 本轮图片会不会白发：生效模型自己看不了图，角色又没有 <c>AnalyzeImage</c> 兜底。
    ///
    /// 为真时附件盘上出一条警示，<b>但不阻止发送、也不替用户换模型</b>——
    /// 选了模型就一律尊重它（见 <see cref="ResolveVisionModel"/>）。警示存在的意义只是
    /// 别让「气泡里显示着图、模型只收到一行路径」这件事悄悄发生。
    /// </summary>
    public bool IsImageUnreadableWarningVisible
    {
        get
        {
            // 一个模型都还没选时不警示:发送链路那时会主动解析一次,很可能解析出视觉模型。
            // 而在绑定读的 getter 里做那次解析会真的去启动模型,不能干
            ModelRunningData? model = EffectiveModel();
            if (model == null) return false;

            return VisionFallback.WillDropImages(Attachments.Any(x => x.IsImage), model.IsVisionModel,
                _host.HasVisionFallback);
        }
    }

    /// <summary>
    /// 重算发图警示。切模型、切会话、换角色之后由宿主视图模型调用——
    /// 附件盘刻意不订阅那些全局单例事件（订阅就得跟着反注销，本类没有生命周期钩子）
    /// </summary>
    public void NotifyVisionStateChanged() => OnPropertyChanged(nameof(IsImageUnreadableWarningVisible));

    /// <summary>添加文件附件</summary>
    public void AddAttachmentPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return;

        // 目录无法作为文件附件读取与预览:拖放路径已把它转成输入框文本,这里兜底挡掉其它入口
        if (Directory.Exists(path))
        {
            Log.Warning($"Attachment path is a directory, ignored: {path}");
            return;
        }

        Attachments.Add(new ConversationAttachment
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            MediaType = ImageFormats.MediaTypeFromPath(path, "application/octet-stream"),
        });
    }

    /// <summary>添加内存字节附件(如粘贴图片)</summary>
    public void AddAttachmentBytes(byte[] bytes, string mediaType = "image/png", string? fileName = null)
    {
        if (bytes == null || bytes.Length == 0) return;
        Attachments.Add(new ConversationAttachment
        {
            Bytes = bytes,
            FileName = fileName ?? $"pasted_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png",
            MediaType = mediaType,
        });
    }

    /// <summary>
    /// 取走并清空待发附件。发送那一刻调用——之后输入区就该是空的，
    /// 而取走的这一批还要用于构造消息与气泡里的图片
    /// </summary>
    /// <returns>待发附件；没有附件时为 null</returns>
    public List<ConversationAttachment>? TakePending()
    {
        if (Attachments.Count == 0) return null;
        List<ConversationAttachment> taken = Attachments.ToList();
        Attachments.Clear();
        return taken;
    }

    [RelayCommand]
    private void RemoveAttachment(ConversationAttachment item)
    {
        Attachments.Remove(item);
    }

    [RelayCommand]
    private async Task AddAttachment()
    {
        var file = await App.FilesService.OpenFileAsync(UIManager.GetFocusWindow());
        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) AddAttachmentPath(path);
    }

    [RelayCommand]
    private void PreviewAttachment(ConversationAttachment item)
    {
        // 非图片文件:打开其所在目录
        if (!item.IsImage)
        {
            if (!string.IsNullOrEmpty(item.FilePath))
                App.FilesService.OpenFolder(Path.GetDirectoryName(item.FilePath) ?? item.FilePath);
            return;
        }

        Bitmap? bitmap = null;
        try
        {
            if (item.Bytes != null)
            {
                using var stream = new MemoryStream(item.Bytes);
                bitmap = new Bitmap(stream);
            }
            else if (!string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath))
            {
                bitmap = new Bitmap(item.FilePath);
            }
        }
        catch (Exception e)
        {
            Log.Warning($"Preview attachment failed '{item.FileName}': {e.Message}");
            return;
        }

        // 这张是本方法现解出来的、没有第二个持有者,所以走接管重载让预览窗直接吃掉。
        // 走 Copy 重载会白克隆一份(整轮 PNG 编解码),而原图没人释放
        // 对齐方式沿用 Copy 重载原本的居中默认值,换重载不该顺手挪动预览窗的位置
        if (bitmap != null)
            UIManager.ShowPreviewImageWindowAtMousePosition(bitmap, horizontalAlignment: HorizontalAlignment.Center,
                verticalAlignment: VerticalAlignment.Center);
    }

    /// <summary>
    /// 把用户输入与这一批附件组装成一条用户消息。
    /// 视觉模型下图片内联为字节（缩放重编码之后的那一份），否则一律降级为路径文本引用。
    /// </summary>
    /// <param name="text">用户输入的正文</param>
    /// <param name="attachments">本轮附件；为空时等价于一条纯文本消息</param>
    /// <returns>用户消息</returns>
    public ChatMessage BuildUserMessage(string text, List<ConversationAttachment>? attachments)
    {
        if (attachments == null || attachments.Count == 0)
            return WithIdentity(new ChatMessage(ChatRole.User, text));

        bool isVision = ResolveVisionModel(attachments);
        List<AIContent>? contents = isVision ? new() { new TextContent(text) } : null;
        List<string> fileReferences = new();

        foreach (ConversationAttachment attachment in attachments)
        {
            // 仅图片且为视觉模型时内联字节;其余文件一律以路径文本引用
            DataContent? inline = isVision && attachment.IsImage ? TryInline(attachment) : null;
            if (inline != null) contents!.Add(inline);
            // agent 形态下内联的图也带路径:视觉模型只拿到字节,要改这张图时没有路径可传(ADR 0052)
            if (inline == null || _host.IsAgentSession) fileReferences.Add(ReferenceOf(attachment));
        }

        // 文件引用与用户文本合成同一份文本:同一条 user 消息只保留一块 text。
        // 曾拆成「用户正文 + [Attached file] 引用」两块 TextContent,部分 OpenAI 兼容网关会 400
        return isVision
            ? WithIdentity(ComposeVisionMessage(contents!, text, fileReferences))
            : WithIdentity(new ChatMessage(ChatRole.User, JoinUserTextWithFileReferences(text, fileReferences)));
    }

    /// <summary>
    /// 给用户消息盖稳定标识。界面在它落盘之前就要认它（乐观气泡、流式配对），
    /// 而服务端只给模型回复发标识——用户消息的标识只能由我们造
    /// </summary>
    /// <param name="message">用户消息</param>
    /// <returns>同一条消息</returns>
    private static ChatMessage WithIdentity(ChatMessage message)
    {
        ChatMessageIdentity.Ensure(message);
        return message;
    }

    /// <summary>
    /// 群发言的正文与图片。群壳自己不问模型，成员的模型能不能看图又各不相同，所以两样都给：
    /// 每个附件的路径引用拼进正文（看不了图的成员靠它用识图工具），图片再内联一份
    /// （群气泡靠它显示，调度器只转交给看得了图的成员）
    /// </summary>
    /// <param name="text">用户输入的正文</param>
    /// <param name="attachments">本条附件；为空时正文原样、没有图片</param>
    /// <returns>正文与图片</returns>
    public (string Text, List<DataContent>? Images) BuildGroupPost(string text,
        List<ConversationAttachment>? attachments)
    {
        if (attachments == null || attachments.Count == 0) return (text, null);

        List<DataContent> images = new();
        List<string> fileReferences = new();
        foreach (ConversationAttachment attachment in attachments)
        {
            fileReferences.Add(ReferenceOf(attachment));
            if (attachment.IsImage && TryInline(attachment) is { } inline) images.Add(inline);
        }

        return (JoinUserTextWithFileReferences(text, fileReferences), images.Count > 0 ? images : null);
    }

    /// 图片读成要发出去的那一份。只缩这一份:磁盘附件与界面预览仍是原图,AnalyzeImage 拿到的也还是原文件
    private static DataContent? TryInline(ConversationAttachment attachment)
    {
        try
        {
            byte[] data = attachment.Bytes ?? File.ReadAllBytes(attachment.FilePath!);
            (byte[] inlineBytes, string inlineType) = ConversationImageDownscaler.Downscale(data, attachment.MediaType);
            // 缩图失败会返回空字节；空 DataContent 会被网关拒，整条请求白发
            if (inlineBytes.Length == 0 || !ImageFormats.CanServeToVision(inlineType)) return null;
            return new DataContent(inlineBytes, inlineType);
        }
        catch (Exception e)
        {
            Log.Warning($"Attachment load failed '{attachment.FileName}': {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 视觉消息组装：图片内联为 DataContent，文件引用合并进第一条 TextContent，
    /// 不让同一条 user 消息出现两份文本块。
    /// </summary>
    /// <param name="contents">已含文本与内联图片的内容集合</param>
    /// <param name="text">用户输入</param>
    /// <param name="fileReferences">附件路径引用</param>
    /// <returns>用户消息</returns>
    internal static ChatMessage ComposeVisionMessage(List<AIContent> contents, string text, List<string> fileReferences)
    {
        if (fileReferences.Count > 0)
            contents[0] = new TextContent(JoinUserTextWithFileReferences(text, fileReferences));
        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>
    /// 用户文本与附件路径引用合并为同一条文本；正文与引用区用 <c>***</c> 隔开。
    /// 视觉/非视觉两条发送路径共用，保证同一批附件到哪儿都是同一种拼法。
    /// </summary>
    /// <param name="text">用户输入；未打字时为空串</param>
    /// <param name="fileReferences">附件路径</param>
    /// <returns>合并后的单一文本</returns>
    internal static string JoinUserTextWithFileReferences(string text, IReadOnlyList<string> fileReferences)
    {
        string reference = string.Join('\n', fileReferences.Select(x => $"[Attached file: {x}]"));
        return string.IsNullOrEmpty(text) ? reference : $"{text}\n\n***\n{reference}";
    }

    /// <summary>
    /// 本轮图片该内联还是降级成路径引用，取决于生效的模型能否自己看图。
    ///
    /// <b>已经选了模型就一律尊重它</b>：选了个看不了图的模型，图片就走路径引用，
    /// 由 <c>AnalyzeImage</c> 去委托视觉模型答（装配那侧正是「当前模型看不了图才挂 AnalyzeImage」）。
    /// 替用户把模型换掉会让「行为突然变了」无法归因，而且他选那个模型往往是有原因的。
    ///
    /// 只有<b>一个模型都还没选</b>时才主动解析一次：那种情况下发送链路下游的
    /// LazyChatClient 会按 <c>isVision=false</c> 兜底，挑中的很可能是不支持识图的偏好模型，
    /// 而此刻并没有任何用户选择会被覆盖。解析不到视觉模型则维持原状，同样走路径引用降级。
    /// </summary>
    /// <param name="attachments">本轮附件</param>
    /// <returns>最终生效的模型是否支持识图</returns>
    private bool ResolveVisionModel(List<ConversationAttachment> attachments)
    {
        ModelRunningData? effectiveModel = EffectiveModel();
        if (effectiveModel != null) return effectiveModel.IsVisionModel;
        if (!attachments.Any(x => x.IsImage)) return false;

        LlmManager.Instance.TryCheckModelRunning(true);
        ModelRunningData? resolved = LlmManager.Instance.CurrentRunningModel;
        if (resolved?.IsVisionModel != true) return false;

        // 自动挑人这件事要留痕:后续"为什么用的是这个模型"只能靠它回答
        Log.Warning($"Resolved vision model '{resolved.ModelName}' to send an image (none was selected).");
        return true;
    }

    /// 生效模型:会话绑定的专属模型优先于全局当前模型,口径与 SessionModelLabel / LazyChatClient 一致
    private ModelRunningData? EffectiveModel() =>
        _host.Session?.ChatModelRunningData ?? LlmManager.Instance.CurrentRunningModel;

    /// <summary>
    /// 附件的文本引用。粘贴来的图片会先落盘再引用其路径——否则模型只会收到一个
    /// 自动生成的文件名，既没有内容也没有可读取的位置，识图工具也用不了它。
    /// </summary>
    private string ReferenceOf(ConversationAttachment attachment)
    {
        string? path = attachment.ResolveFilePath();
        if (path == null) return attachment.FileName;

        // 只有应用自己落盘的文件才登记为会话所有物;用户从磁盘选的原始文件不能跟着会话被删
        if (attachment.IsInMemory) _pendingOwnedFiles.Add(path);
        return path;
    }

    /// <summary>
    /// 把本轮落盘的附件登记到会话上。首轮发送时会话还不存在
    /// (EnsureSessionAsync 在 RunTurnAsync 内部才建会话)，所以先攒着，会话就绪后再写入。
    /// 这正是本类取会话要用委托而非构造时吃一个实例的原因。
    /// </summary>
    public void FlushOwnedFiles()
    {
        if (_pendingOwnedFiles.Count == 0) return;

        ChatSession? session = _host.Session;
        if (session != null)
        {
            session.OwnedAttachmentFiles.AddRange(_pendingOwnedFiles);
            session.SaveMeta(); //附件清单是头字段
        }

        _pendingOwnedFiles.Clear();
    }

    /// <summary>
    /// 读出附件字节，供气泡显示。非视觉模型下附件没有内联进消息，
    /// 但用户附了图就该在界面上看到，所以气泡回落到附件本身
    /// </summary>
    /// <param name="attachment">附件</param>
    /// <returns>字节；读取失败为空</returns>
    internal static ReadOnlyMemory<byte> ReadAttachmentBytes(ConversationAttachment attachment)
    {
        if (attachment.Bytes != null) return attachment.Bytes;
        try
        {
            return string.IsNullOrEmpty(attachment.FilePath)
                ? ReadOnlyMemory<byte>.Empty
                : File.ReadAllBytes(attachment.FilePath);
        }
        catch (Exception e)
        {
            Log.Warning($"Read attachment failed '{attachment.FileName}': {e.Message}");
            return ReadOnlyMemory<byte>.Empty;
        }
    }
}
