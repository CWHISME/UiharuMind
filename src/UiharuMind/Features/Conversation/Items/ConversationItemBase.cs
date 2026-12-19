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
/// 通用会话条目基类:仅含展示与动作契约,不引用任何具体会话/角色类型,
/// 供 Agent 工作区与(后续)角色聊天共用。
/// </summary>
public abstract partial class ConversationItemBase : ObservableObject
{
    [ObservableProperty] private string _senderName = string.Empty;
    [ObservableProperty] private string _timestamp = string.Empty;

    // 头像:小而长寿,且 IconUtils 可能返回全进程共用的那几张默认图,
    // 释放它会把整个进程的头像一起清空。进程级缓存,不 Dispose
    [ObservableProperty] private Bitmap? _icon;
    [ObservableProperty] private IBrush _senderColor = Brushes.Gray;
    [ObservableProperty] private string _message = string.Empty;
    [ObservableProperty] private bool _isDone = true;

    /// <summary>正文被重新赋值时调用（含流式逐拍赋值）；子类需要从 <see cref="Message"/> 派生展示视图时重写</summary>
    partial void OnMessageChanged(string value) => OnMessageUpdated();

    /// <summary>正文变化钩子。重算成本按子类自担：高频的流式赋值里应当先判断自己是否真的依赖正文</summary>
    protected virtual void OnMessageUpdated()
    {
    }

    // 四个回调决定四个按钮显不显示,而气泡是先上屏、一轮结束后才由 WireItemActions 接上它们的。
    // 因此必须是可观察的:普通属性赋值不抛通知,悬停菜单一旦在接线之前实例化过,
    // 就会一直停在"只有复制按钮",要切走会话重建条目才恢复

    /// <summary>编辑完成回调(为空则隐藏编辑按钮)</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanEdit))]
    private Action<ConversationItemBase>? _editedCallback;

    /// <summary>删除回调(为空则隐藏删除按钮)。异步:删除前要弹确认</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDelete))]
    private Func<ConversationItemBase, Task>? _deleteCallback;

    /// <summary>重试回调(为空则隐藏重试按钮)。异步:重试可能会弹确认(跨度大时先问)</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRetry))]
    private Func<ConversationItemBase, Task>? _retryCallback;

    /// <summary>
    /// 分叉回调：从本条消息处复制出一个新对话（为空则隐藏分叉按钮）。
    /// 聊天页原有能力，统一到本条目体系时必须保留，否则是功能回退。
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanBranch))]
    private Action<ConversationItemBase>? _branchCallback;

    /// <summary>朗读回调(为空则隐藏朗读按钮)。再点一次是停，所以要允许并发执行</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanReadAloud))]
    private Func<ConversationItemBase, Task>? _readAloudCallback;

    /// <summary>这条正在朗读到哪一步</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsReadingAloud))]
    private EReadAloudState _readAloudState;

    /// <summary>
    /// 条目被永久丢弃时释放它持有的大位图（切会话、删条目、重跑截断历史）。
    ///
    /// <b>必须在条目已经从集合里摘掉之后调用</b>：还挂在界面上的位图一释放，下一帧渲染就撞上去。
    /// <see cref="Icon"/> 刻意不在此释放——头像可能是 <c>IconUtils</c> 那几张进程级共用的默认图。
    /// </summary>
    public virtual void ReleaseImages()
    {
    }

    /// <summary>是否用户侧条目(右对齐)</summary>
    public virtual bool IsUser => false;

    /// <summary>是否系统条目(居中、无头像)</summary>
    public virtual bool IsSystem => false;

    /// <summary>
    /// 是否旁白条目(居中、无头像、无发送者名)。目前只有开场白是——
    /// 它是角色的台词但不是"角色在跟你说话"，所以不画成气泡对话的一方。
    /// </summary>
    public virtual bool IsNarration => false;

    /// <summary>内容水平对齐</summary>
    public HorizontalAlignment Alignment =>
        IsSystem || IsNarration ? HorizontalAlignment.Center :
        IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>头像所在列(布局 Grid 为 Auto,*,Auto)</summary>
    public int AvatarColumn => IsUser ? 2 : 0;

    /// <summary>是否显示头像</summary>
    public bool ShowAvatar => !IsSystem && !IsNarration && Icon != null;

    /// <summary>是否显示发送者名字</summary>
    public bool ShowSenderName => !IsNarration;

    /// <summary>
    /// 说这句话的角色（朗读时按它取角色的声音）；用户、旁白、不知道是谁的为 null
    /// </summary>
    public string? CharacterId { get; init; }

    /// <summary>
    /// 卡片高度是否已经定型。未定型的卡（流式文本/思考、运行中或结果未回的工具卡、待决审批等）
    /// 不卸载成占位：占位钉的是量到那一刻的高度，后面内容一变就对不上。
    /// </summary>
    public virtual bool IsHeightStable => true;

    /// <summary>
    /// 本条目对应的历史消息。编辑/删除/重试/分叉都需要据此定位到历史里的那一条；
    /// 为空表示该条目不对应单条消息（如流式进行中的占位、框架注入的内容），此时不提供这些操作。
    /// </summary>
    public Microsoft.Extensions.AI.ChatMessage? SourceMessage
    {
        get => _sourceMessage;
        set
        {
            _sourceMessage = value;
            // 有来源就该有身份：两者是同一个事实的两个面（它属于哪条消息）。
            // 显式定过身份的（转录器、回放）不动——一条消息拆出的多张同类卡靠序号区分，
            // 这里推不出序号，只给一个兜底值
            if (value != null && Identity == null)
                Identity = ConversationItemIdentity.ForMessage(value, ConversationItemKinds.Of(this));
            RefreshFromSource();
        }
    }

    private Microsoft.Extensions.AI.ChatMessage? _sourceMessage;

    /// <summary>
    /// 条目的稳定身份：它对应哪条消息的哪个内容块。判重、对账、裁剪锚点都问它，
    /// 不再问对象引用或显示文本（两者都会失配，见 <see cref="ConversationItemIdentity"/>）。
    ///
    /// <para>
    /// 流式阶段消息还没落盘，这里是临时身份；落盘配对后由 <c>Rebind</c> 换成正式身份。
    /// 为 null 表示这个条目不对应任何历史消息（占位卡、错误提示、审批卡）。
    /// </para>
    /// </summary>
    public ConversationItemIdentity? Identity { get; private set; }

    /// <summary>
    /// 画出它的那个<b>流段</b>（一次服务调用一个键）。断流重发要撤销「这一发画出来的东西」，
    /// 而撤销的判据不能是下标：消息边界一收段，回调末尾就会裁窗口（从头部摘条目），
    /// 后面所有下标当场左移，记下来的位置下一拍就指错地方。
    ///
    /// <para>
    /// 也不能只靠 <see cref="Identity"/>：审批卡与错误提示<b>没有身份</b>（它们不对应任何
    /// 历史消息，刻意不参与判重），按身份撤销会把它们漏在界面上——一张点不到的审批卡
    /// 会让那一轮永远等不到回应。
    /// </para>
    /// </summary>
    public string? StreamSegmentKey { get; internal set; }

    /// <summary>
    /// 给条目定身份。只在创建时与配对回填时调——身份一旦定下就不该再变，
    /// 否则「已渲染集合」会与集合里的条目对不上
    /// </summary>
    /// <param name="identity">身份</param>
    public void SetIdentity(ConversationItemIdentity identity) => Identity = identity;

    /// <summary>
    /// 把临时身份换成正式身份（消息落盘、标识已知时）。条目对象本身不动，界面因此不会闪
    /// </summary>
    /// <param name="message">配对到的历史消息</param>
    public void RebindIdentity(Microsoft.Extensions.AI.ChatMessage message)
    {
        if (Identity is not { } identity) return;
        Identity = identity.Rebind(message);
    }

    /// <summary>
    /// 从来源消息重读挂在它身上的标记（接上来源时自动调；标记是事后盖的，由调用方在那之后再刷一次）
    /// </summary>
    public virtual void RefreshFromSource()
    {
    }

    /// <summary>是否可编辑</summary>
    public bool CanEdit => EditedCallback != null;

    /// <summary>是否可删除</summary>
    public bool CanDelete => DeleteCallback != null;

    /// <summary>是否可重试</summary>
    public bool CanRetry => RetryCallback != null;

    /// <summary>是否可分叉</summary>
    public bool CanBranch => BranchCallback != null;

    /// <summary>是否可朗读：流式还没出完时不给</summary>
    public bool CanReadAloud => ReadAloudCallback != null && IsDone;

    /// <summary>正在准备或正在念（按钮换成「停止」）</summary>
    public bool IsReadingAloud => ReadAloudState != EReadAloudState.Idle;

    partial void OnIsDoneChanged(bool value) => OnPropertyChanged(nameof(CanReadAloud));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ReadAloud() => ReadAloudCallback?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private void Copy()
    {
        App.Clipboard.CopyToClipboard(Message, true, true);
    }

    [RelayCommand]
    private async Task Edit()
    {
        if (EditedCallback == null) return;
        string? result = await UIManager.ShowStringEditWindow(Message, title: Loc.Text(LangKey.EditMessageTitle));
        if (result == null) return;
        Message = result;
        EditedCallback.Invoke(this);
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (DeleteCallback != null) await DeleteCallback(this);
    }

    [RelayCommand]
    private async Task Retry()
    {
        if (RetryCallback != null) await RetryCallback(this);
    }

    [RelayCommand]
    private void Branch()
    {
        BranchCallback?.Invoke(this);
    }
}
