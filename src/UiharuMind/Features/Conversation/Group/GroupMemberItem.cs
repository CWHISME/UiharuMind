using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Tools.BackgroundTasks;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Group;

/// <summary>
/// 成员列表里的一项：显示名、头像、用量、四个状态标（发言中 / 私聊中 / 等审批 / 网络失败）。
/// <para>
/// 四个标互斥由 <c>Shows*</c> 三个派生属性表达，刷新由成员列表统一驱动，条目自己不轮询。
/// </para>
/// </summary>
/// <summary>成员列表里的一项</summary>
public sealed partial class GroupMemberItem : ObservableObject
{
    private readonly ChatSessionMeta _meta;
    private readonly CharacterData _character;
    private readonly Action<GroupMemberItem> _remove;
    private readonly Action<GroupMemberItem, int> _move;

    /// <summary>角色描述：副标题的主行，空时折叠（不占位）。模型名行内不再出现，模型 tooltip 收进下半部分统计条</summary>
    public string Description => _character.Description?.Trim() ?? "";

    /// <summary>有没有可显示的角色描述</summary>
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>模型用量（底部统计行、进度条；模型 tooltip 由下半部分整条容器承载，usage 没数据也始终可悬停）</summary>
    public SessionUsageStats Usage { get; }

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="meta">成员会话的元数据</param>
    /// <param name="isHost">是不是本群主持人</param>
    /// <param name="remove">移出群聊（要确认，交给成员列表）</param>
    /// <param name="move">挪发言顺序（第二个参数负数往前、正数往后，交给成员列表）</param>
    public GroupMemberItem(ChatSessionMeta meta, bool isHost, Action<GroupMemberItem> remove,
        Action<GroupMemberItem, int> move)
    {
        SessionId = meta.SessionId;
        IsHost = isHost;
        _meta = meta;
        _remove = remove;
        _move = move;
        _character = SessionManager.CharacterOf(meta);
        Usage = new SessionUsageStats(meta.SessionId);
        _ = RefreshStatsAsync();
    }

    /// <summary>
    /// 后台预演一次装配拿到固定开销（与右栏能力统计同一路径，数字可对账，群场景段也算在内），
    /// 随后取会话本体的真实占用。预演失败（角色已删、装配异常）停在占位符，不打断成员列表
    /// </summary>
    private async Task RefreshStatsAsync()
    {
        try
        {
            AgentCapabilitySnapshot snapshot = await Task.Run(() =>
            {
                string scene = SessionManager.Instance.Load(SessionId) is { } session
                    ? GroupSceneSource.For(session)
                    : string.Empty;
                return CharacterRunnerFactory.Instance.PreviewCapabilitiesAsync(
                    AgentBuildProfile.FromDraft(_character, GroupChatSessions.WorkspaceOf(_meta), GroupChatSessions.PermissionOf(_meta),
                        SessionManager.IsAgentSide(_meta), scene));
            });
            Usage.FixedTokens = snapshot.EstimatedTokens;
        }
        catch
        {
            // 停在占位符
        }

        RefreshUsage();
    }

    /// <summary>重读成员会话的用量</summary>
    public void RefreshUsage() => Usage.Refresh();

    /// <summary>成员会话标识</summary>
    public string SessionId { get; }

    /// <summary>显示名</summary>
    public string Name => _character.CharacterName;

    /// <summary>是不是本群主持人（名字旁挂徽章）</summary>
    [ObservableProperty] private bool _isHost;

    /// <summary>头像</summary>
    public Bitmap? Icon => IconUtils.GetCharacterBitmapOrDefault(_character);

    /// <summary>此刻是不是群里的发言人（右栏标出正在说的那一位）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSpeaking))]
    [NotifyPropertyChangedFor(nameof(ShowsPrivateChat))]
    private bool _isSpeaking;

    /// <summary>他这一轮是不是停着等审批（右栏标「等审批」，点开他的会话能批）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSpeaking))]
    [NotifyPropertyChangedFor(nameof(ShowsPrivateChat))]
    [NotifyPropertyChangedFor(nameof(ShowsNetworkFailed))]
    private bool _isAwaitingApproval;

    /// <summary>他的会话此刻有没有轮次在跑（群轮或私聊轮）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPrivateChat))]
    [NotifyPropertyChangedFor(nameof(ShowsNetworkFailed))]
    private bool _isRunning;

    /// <summary>
    /// 他上一轮整轮没跑成（请求失败）。群里那一轮没有渲染落点，失败就是一片空白，
    /// 和「主动不接话」看不出区别——这一行是唯一说明「不是她不想说」的地方
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsNetworkFailed))]
    private bool _isNetworkFailed;

    /// <summary>他名下有没有在跑的后台任务（名字旁挂蓝点，悬停看任务说明）</summary>
    [ObservableProperty]
    private bool _hasBackgroundTask;

    /// <summary>悬停提示：在跑的后台任务一句话说明，一行一个</summary>
    [ObservableProperty]
    private string _backgroundTaskTip = "";

    /// <summary>重读他名下在跑的后台任务：任务开始/结束、群右栏装载时刷</summary>
    public void RefreshBackgroundTasks()
    {
        IReadOnlyList<IBackgroundTask> tasks = BackgroundTaskRegistry.RunningOf(SessionId);
        HasBackgroundTask = tasks.Count > 0;
        BackgroundTaskTip = tasks.Count == 0
            ? ""
            : string.Join("\n", tasks.Select(t => string.IsNullOrWhiteSpace(t.Description)
                ? t is BackgroundTask shell ? shell.Command : ""
                : t.Description));
    }

    /// <summary>标「发言中」：等审批时让位给「等审批」，两个标不同时挂</summary>
    public bool ShowsSpeaking => IsSpeaking && !IsAwaitingApproval;

    /// <summary>标「私聊中」：在跑，但不是群里这一轮——回复只有用户看得到，不进群</summary>
    public bool ShowsPrivateChat => IsRunning && !IsSpeaking && !IsAwaitingApproval;

    /// <summary>标「网络失败」：上一轮没跑成、此刻也不在跑（在跑就是新的那一轮了，让位给发言中）</summary>
    public bool ShowsNetworkFailed => IsNetworkFailed && !IsRunning && !IsAwaitingApproval;

    /// <summary>
    /// 这一轮收场了：标上或撤掉「没接上」。只改显示，不落盘
    /// </summary>
    /// <param name="failed">整轮没跑成为 true</param>
    public void MarkTurnOutcome(bool failed) => IsNetworkFailed = failed;

    /// <summary>打开他自己的会话：与子会话同一个浮窗，可看可聊</summary>
    [RelayCommand]
    private void Open() => SubSessionWindowOpener.Open(SessionId);

    /// <summary>移出群聊</summary>
    [RelayCommand]
    private void Remove() => _remove(this);

    /// <summary>不是第一位，能往前挪</summary>
    public bool CanMoveUp { get; init; }

    /// <summary>不是最后一位，能往后挪</summary>
    public bool CanMoveDown { get; init; }

    /// <summary>发言顺序往前挪一位</summary>
    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => _move(this, -1);

    /// <summary>发言顺序往后挪一位</summary>
    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => _move(this, 1);
}
