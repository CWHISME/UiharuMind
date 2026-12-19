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
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Audio;
using UiharuMind.Shared.Utils.Tools;
using UiharuMind.Shared.Windows;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Resources.Lang;
using UiharuMind.Shared.WindowManagement;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 标准文本气泡条目(支持流式追加),ConversationView 内置其模板
/// </summary>
public partial class TextConversationItem : ConversationItemBase, IStreamFlushTarget
{
    private readonly StringBuilder _buffer = new();
    private readonly object _bufferGate = new(); //追加来自推理线程,冲刷在 UI 线程,两边都要过锁
    private readonly bool _isUser;
    private readonly bool _isNarration;
    private readonly ThumbnailStrip _messageImages = new();
    private int _imageCount; //来源张数：同步给出，气泡布局不等解码

    /// <summary>气泡缩略图的解码宽度：显示边长 320，按 2x 屏解得清楚</summary>
    private const int ImageDecodeWidth = 640;

    /// <summary>
    /// UI 侧上屏间隔。流式期间每个 token 都把累积全文重设一次,渲染侧要么做全量文本重排、
    /// 要么重解析整篇 markdown,成本随长度二次增长。50ms(~20Hz)肉眼仍是连续的,
    /// 重排次数却降一个数量级。节拍由 <see cref="StreamFlushPump"/> 统一给,
    /// 尾巴由 <see cref="Flush"/> 保证不丢。
    /// </summary>
    public int FlushIntervalMs => 50;

    public override bool IsUser => _isUser;

    /// <inheritdoc />
    public override bool IsNarration => _isNarration;

    /// <inheritdoc />
    public override bool IsHeightStable => IsDone && !_messageImages.IsLoading;

    /// <summary>群成员的这条回复已贴进群（时间旁挂「已发到群」）；过程话与私聊回复不挂</summary>
    [ObservableProperty] private bool _isPostedToGroup;

    /// <inheritdoc />
    public override void RefreshFromSource() =>
        IsPostedToGroup = !IsUser && SourceMessage is { } source
                                  && Core.AI.Chat.ChatMessageAnnotations.IsPostedToGroup(source);

    // 旁白类(开场白/子代理报告/离席回执)的截断视图。只对旁白启用:它是静态的"扫一眼"内容,
    // 与工具卡统一走同一套截断;用户/助手消息是流式的、正在被阅读,截断会破坏阅读体验。
    // 无内部滚动,高度全靠截断定,超长时显示头部 + 提示行 + 查看全文
    private ToolResultView _view = ToolResultTruncation.Empty;

    /// <summary>气泡真正渲染的正文:旁白超长时是截断后的头部,其余透传原文</summary>
    public string DisplayMessage => IsNarration ? _view.DisplayText : Message;

    /// <summary>正文是否被截断(仅旁白类可能为真;决定「查看全文」入口显隐)</summary>
    public bool IsTruncated => IsNarration && _view.IsTruncated;

    /// <summary>截断提示行文案(未截断时为空串,提示行不显示)</summary>
    public string TruncationHint => IsTruncated ? ToolResultTruncation.FormatTruncationHint(_view) : string.Empty;

    /// <summary>打开全文(卡片上的「查看全文」按钮)。全文一律去独立窗口,理由同工具卡——
    /// 会话流没有虚拟化,几十万字内联进气泡会当场冻住界面</summary>
    [RelayCommand]
    private void ShowFullText()
    {
        // 与工具卡同一支笔:窗口标题就是「查看全文」,不另立资源。
        // 旁白(子代理报告/离席回执)在气泡里就是按 Markdown 渲染的,全文同样直接进预览
        TextFileWindow.ShowText(Loc.Text(LangKey.ToolViewFullText), Message, preview: true);
    }

    /// <inheritdoc />
    protected override void OnMessageUpdated()
    {
        // 非旁白不截断:DisplayMessage 直接透传原文,不跑 Build。
        // 但<b>绑定的是 DisplayMessage 而不是 Message</b>,Message 变化必须转告它,
        // 否则流式气泡收不到更新、一直停在空白(切走切回整段重建才恢复)
        if (!IsNarration)
        {
            OnPropertyChanged(nameof(DisplayMessage));
            return;
        }

        _view = ToolResultTruncation.Build(Message);
        OnPropertyChanged(nameof(DisplayMessage));
        OnPropertyChanged(nameof(IsTruncated));
        OnPropertyChanged(nameof(TruncationHint));
    }

    /// <summary>
    /// 随消息一同显示的图片（多模态消息里的 DataContent），一条消息可以带多张。
    /// 后台只解到缩略图大小，原图点开时从来源现解；<b>由本条目独占并在
    /// <see cref="ReleaseImages"/> 里释放</b>——条目被整体丢弃时没有别人会去释放它们。
    /// </summary>
    public ObservableCollection<ImageThumbnail> MessageImages => _messageImages.Items;

    /// <summary>是否含图片（按来源算，缩略图可能还在解）</summary>
    public bool HasImage => _imageCount > 0;

    /// <summary>气泡里缩略图的边长:多图时缩小,免得几张图把气泡撑成一条长龙</summary>
    public double ImageThumbSize => _imageCount > 1 ? 160 : 320;

    /// <summary>
    /// 气泡之外随这条消息进入模型的内容，折叠起来备查：点名调用的技能正文、附上的记忆清单（ADR 0076）。
    /// </summary>
    [ObservableProperty] private string _injectedText = string.Empty;

    /// <summary>折叠开关上的说明，交代 <see cref="InjectedText"/> 里是什么</summary>
    [ObservableProperty] private string _injectedLabel = string.Empty;

    /// <summary>注入正文是否展开</summary>
    [ObservableProperty] private bool _isInjectedTextExpanded;

    /// <summary>是否有折叠起来的注入正文</summary>
    public bool HasInjectedText => InjectedText.Length > 0;

    /// <param name="isUser">是否用户侧气泡</param>
    /// <param name="isNarration">是否旁白（开场白）；旁白居中、无头像无名字</param>
    public TextConversationItem(bool isUser, bool isNarration = false)
    {
        _isUser = isUser;
        _isNarration = isNarration;
    }

    /// <summary>
    /// 追加一段流式增量
    /// </summary>
    /// <param name="delta">增量文本</param>
    public void Append(string delta)
    {
        lock (_bufferGate) _buffer.Append(delta);
        StreamFlushPump.Request(this);
    }

    /// <summary>
    /// 立即把缓冲同步到 <see cref="ConversationItemBase.Message"/>(段落收尾时调用)。
    /// 节拍器允许最后一次追加晚到一拍，收尾处必须显式冲刷，否则最后几个字会短暂缺失。
    ///
    /// <b>缓冲为空即不是流式条目</b>，此时什么都不做：旁白、后续报告这些是直接赋
    /// <see cref="ConversationItemBase.Message"/> 造出来的，一个字都没进过缓冲，
    /// 照冲不误就是把正文抹成空——表现为气泡当场变空白(后续报告原地替换时踩到过)。
    /// 流式条目在这里恒为非空:它的正文本来就只有缓冲这一个来源。
    /// </summary>
    public void Flush()
    {
        string text;
        // 取快照再赋值:赋值会引发绑定与布局,不该攥着锁做
        lock (_bufferGate) text = _buffer.ToString();
        if (text.Length == 0) return;
        Message = text;
    }

    /// <inheritdoc />
    void IStreamFlushTarget.FlushForDisplay() => Flush();

    /// <summary>
    /// 设置这条消息的图片，后台解码缩略图；解不了的那张跳过。须在界面线程调用
    /// </summary>
    /// <param name="sources">图片来源，按显示顺序</param>
    public void SetImages(IReadOnlyList<ImageThumbnailSource> sources)
    {
        if (sources.Count == 0) return;
        _imageCount = sources.Count;
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(ImageThumbSize));
        _ = _messageImages.LoadAsync(sources, ImageDecodeWidth);
    }

    /// <inheritdoc />
    public override void ReleaseImages()
    {
        _messageImages.Release();
        _imageCount = 0;
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(ImageThumbSize));
    }

    partial void OnInjectedTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasInjectedText));
    }
}
