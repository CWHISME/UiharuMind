using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Chat.Group.Away;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Features.Conversation.SidePanels;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Group;

/// <summary>
/// 群右栏的离席块（ADR 0055）：常态只有一行（状态 + 化身 + 设置），点设置开弹窗填目标、提醒、模型与无限模式。
/// 只在智能体群里有。状态跟着 <see cref="GroupAwayController.StatusChanged"/> 刷新，倒计时每秒走一格
/// </summary>
public sealed partial class GroupAwayViewData : WakeLoopViewData
{
    private readonly ChatSession _group;
    private readonly GroupAwayController _away;
    private GroupAwayStatus? _status;
    private SessionUsageStats? _avatarUsage; //化身会话还没建为 null

    [ObservableProperty]
    private string _goal = string.Empty;

    [ObservableProperty] private string _reminder = string.Empty; //只给化身看的重要提醒

    [ObservableProperty] private bool _infinite; //无限模式：只有用户手动能结束

    [ObservableProperty] private string? _avatarCharacterId; //化身挂的角色；null 为默认化身卡（只定人格风格，职责另有统一注入）

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="group">群壳会话（智能体群）</param>
    /// <param name="messages">结束离席前弹确认用的消息服务</param>
    /// <param name="away">离席控制器；null 取应用里的那一个</param>
    /// <param name="now">当前时刻；null 取本地时间</param>
    public GroupAwayViewData(ChatSession group, IMessageService messages, GroupAwayController? away = null,
        Func<DateTimeOffset>? now = null) : base(group.SessionId, messages, now)
    {
        _group = group;
        _away = away ?? GroupAwayController.Instance;
        // 化身模型走会话模型组件的空态草稿：尚无化身会话，预选存在草稿里，开离席时带入。
        // 化身会话的历史里也可能躺着图（化身模型能看图时群投递连图一起给），换盲模型继续离席
        // 一样会 400，所以张数也要接上（会话未建时为 0，自然不警示）
        ModelPicker = new SessionModelViewData(() => null, () => false, () => { }, AvatarImageCount);
        ModelPicker.Refresh();
        PreselectHostModel(group);
        _status = _away.StatusOf(group.SessionId);
        SyncAvatarUsage();
        _away.StatusChanged += OnStatusChanged;
        SyncTicker();
    }

    /// <summary>化身模型的选项（会话模型组件，空态草稿模式）</summary>
    public SessionModelViewData ModelPicker { get; }

    /// <summary>化身角色的显示名；没选为默认化身</summary>
    public string AvatarCharacterName => AvatarCharacterId is { } id &&
        CharacterManager.Instance.CharacterDataDictionary.TryGetValue(id, out CharacterData? character)
        ? character.CharacterName
        : Loc.Text(LangKey.GroupAwayAvatarCharacterDefault);

    /// <summary>化身挂了别的角色（恢复默认按钮据此显隐）</summary>
    public bool HasCustomAvatarCharacter => AvatarCharacterId != null;

    /// <summary>在离席</summary>
    public override bool IsActive => _status != null;

    /// <summary>群的化身会话已建（化身标题点不点得开）；离席结束后会话还在，照样点得开</summary>
    public bool HasAvatar => _avatarUsage != null;

    /// <summary>化身的模型用量；化身会话还没建为 null</summary>
    public SessionUsageStats? AvatarUsage => _avatarUsage;

    /// <summary>化身调用过模型（标题下的用量行据此显隐）</summary>
    public bool HasAvatarUsage => _avatarUsage?.HasCost == true;

    /// <summary>化身正在跑（单行里转圈还是圆点）</summary>
    public bool IsAvatarRunning => _status?.IsAvatarRunning == true;

    /// <summary>捎话还能不能改：化身还没出过手（没产生聊天）就能改，改了随首轮投递</summary>
    public bool CanEditGoal => _status?.AvatarTurns is null or 0;

    /// <summary>弹窗参数与当前离席不一致（更新按钮据此置灰/点亮）</summary>
    public bool HasChanges => _status != null
        && (Goal != _status.Goal || Reminder != (_status.Reminder ?? string.Empty) || Infinite != _status.IsInfinite);

    /// <summary>单行圆点的配色键（status-dot 按 Tag 选色）：没在离席灰色，离席中蓝色</summary>
    public string DotTag => IsActive ? "Progress" : "Idle";

    /// <summary>单行里的状态行：没在离席是待机文案，离席中是出手次数或化身正在看群</summary>
    public string StatusLine => _status switch
    {
        null => Loc.Text(LangKey.GroupAwayIdle),
        { IsAvatarRunning: true } => Loc.Text(LangKey.GroupAwayAvatarThinking),
        _ => Loc.Text(LangKey.GroupAwayStatusFormat, _status.AvatarTurns),
    };

    /// <summary>延迟唤醒的倒计时；没在等为空。等成员后台时显示等待文案——那是兜底重判的时刻，化身到点不一定出来</summary>
    public override string CountdownLine => _status?.WaitingBackground == true
        ? Loc.Text(LangKey.GroupAwayWaitingBackground)
        : CountdownOf(LangKey.GroupAwayCountdownFormat);

    /// <inheritdoc />
    protected override DateTimeOffset? WakeAt => _status?.WakeAt;

    /// <inheritdoc />
    protected override LangKey EndConfirmKey => LangKey.GroupAwayEndConfirm;

    /// <summary>摘掉订阅、停掉倒计时</summary>
    public override void Dispose()
    {
        _away.StatusChanged -= OnStatusChanged;
        ModelPicker.Dispose();
        base.Dispose();
    }

    [RelayCommand]
    private void Start()
    {
        // 空态草稿：没选过为 null，即跟随全局
        string? model = ModelPicker.PeekDraft();
        if (!_away.Start(_group, Goal, model, Reminder, Infinite, AvatarCharacterId)) return;
        Goal = string.Empty;
        Reminder = string.Empty;
        Infinite = false;
    }

    /// <summary>从角色选择器里定下化身挂的角色（只在没离席时可选）</summary>
    /// <param name="character">选中的角色</param>
    public void PickAvatarCharacter(CharacterData character)
    {
        AvatarCharacterId = character.CharacterId;
    }

    /// <summary>按标识或名字找一个智能体角色，定为化身挂的角色（开发脚本用）</summary>
    /// <param name="reference">角色标识或显示名</param>
    /// <returns>找到了为 true</returns>
    public bool TryPickAvatarCharacter(string reference)
    {
        CharacterData? character = CharacterManager.Instance.CharacterDataDictionary.Values
            .FirstOrDefault(x => x.IsAgent && (x.CharacterId == reference || x.CharacterName == reference));
        if (character == null) return false;
        AvatarCharacterId = character.CharacterId;
        return true;
    }

    /// <summary>化身角色恢复默认</summary>
    [RelayCommand]
    private void ResetAvatarCharacter()
    {
        AvatarCharacterId = null;
    }

    partial void OnAvatarCharacterIdChanged(string? value)
    {
        OnPropertyChanged(nameof(AvatarCharacterName));
        OnPropertyChanged(nameof(HasCustomAvatarCharacter));
    }

    /// <summary>打开离席设置弹窗（捎话、提醒、模型、无限模式都搬了进去）；离席中先对齐当前实际参数</summary>
    [RelayCommand]
    private async Task OpenSetup()
    {
        SyncFromAway();
        // 用户此刻正是要挑模型，那张数警示得是当下的：化身会话是第一次离席才建的，
        // 构建时数为 0，不在这里补刷新就会整个生命周期停在 0
        ModelPicker.Refresh();
        await GroupAwaySetupWindow.ShowAsync(this);
    }

    /// <summary>
    /// 把弹窗输入对齐到正在进行的离席实际参数：开始后本地属性已清零，直接显示会误导
    /// （无限模式 toggle 尤其——它跟着的是会话里那份，不是本地这份）
    /// </summary>
    private void SyncFromAway()
    {
        if (_status is not { } status) return;
        Goal = status.Goal;
        Reminder = status.Reminder ?? string.Empty;
        Infinite = status.IsInfinite;
        // 离席中角色不可改：显示化身会话正在挂的那一张（默认卡显示为默认化身）
        if (SessionManager.Instance.Load(status.AvatarSessionId) is { } avatar &&
            avatar.CharacterId != nameof(DefaultCharacter.GroupAvatarAgent))
        {
            AvatarCharacterId = avatar.CharacterId;
        }
        else
        {
            AvatarCharacterId = null;
        }
    }

    /// <summary>把弹窗里的捎话、提醒与无限模式写回正在进行的离席（提醒与无限模式下一轮生效）</summary>
    [RelayCommand]
    private void Update()
    {
        if (_status == null) return;
        if (!_away.Update(_group.SessionId, Goal, Reminder, Infinite)) return;
        // 更新后基准换成会话新值：变化清空，按钮回到置灰
        _status = _away.StatusOf(_group.SessionId);
        OnPropertyChanged(nameof(HasChanges));
    }

    partial void OnGoalChanged(string value) => OnPropertyChanged(nameof(HasChanges));
    partial void OnReminderChanged(string value) => OnPropertyChanged(nameof(HasChanges));
    partial void OnInfiniteChanged(bool value) => OnPropertyChanged(nameof(HasChanges));

    /// <summary>
    /// 某个会话刚报了一次用量（已在 UI 线程上）。是本群化身就刷它的用量行
    /// </summary>
    /// <param name="sessionId">报用量的会话</param>
    public void OnSessionUsageReported(string sessionId)
    {
        if (IsDisposed) return;
        if (_avatarUsage == null)
        {
            // 化身会话可能是这一拍才建出来（第一次离席）：实例还没建，补建并读数
            SyncAvatarUsage();
            return;
        }
        if (_avatarUsage.SessionId != sessionId) return;
        _avatarUsage.Refresh();
        OnPropertyChanged(nameof(HasAvatarUsage));
    }

    /// <inheritdoc />
    protected override void EndCore() => _away.End(_group.SessionId);

    /// <inheritdoc />
    protected override void WakeNowCore() => _away.WakeNow(_group.SessionId);

    [RelayCommand]
    private void OpenAvatar()
    {
        // 离席结束后化身会话还在，照样点得开
        string? id = _status?.AvatarSessionId ?? _avatarUsage?.SessionId;
        if (id != null) SubSessionWindowOpener.Open(id);
    }

    // 默认用主持人的模型（没有主持人取第一位成员的）：化身做的是判断活，值得给群里最强的那个
    private void PreselectHostModel(ChatSession group)
    {
        string? memberId = group.GroupHostSessionId ?? group.GroupMemberSessionIds.FirstOrDefault();
        string? modelName = memberId == null ? null : SessionManager.Instance.GetMeta(memberId)?.SessionModelName;
        if (modelName == null) return;
        if (ModelPicker.Options.FirstOrDefault(x => !x.IsDefault && x.ModelName == modelName) is { } match)
            ModelPicker.SelectedOption = match;
    }

    /// <inheritdoc />
    protected override void ReloadStatus() => _status = _away.StatusOf(_group.SessionId);

    /// <inheritdoc />
    protected override void OnStatusReloaded()
    {
        OnPropertyChanged(nameof(IsAvatarRunning));
        OnPropertyChanged(nameof(CanEditGoal));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(DotTag));
        OnPropertyChanged(nameof(StatusLine));
        SyncAvatarUsage();
    }

    // 化身会话在第一次离席时才建，之后跨离席保留：没建过的每次状态变化再找一次
    private void SyncAvatarUsage()
    {
        if (_avatarUsage == null)
        {
            string? id = _status?.AvatarSessionId ?? GroupAvatar.MetaOf(_group.SessionId)?.SessionId;
            if (id == null) return;
            _avatarUsage = new SessionUsageStats(id);
            OnPropertyChanged(nameof(HasAvatar));
            OnPropertyChanged(nameof(AvatarUsage));
        }

        _avatarUsage.Refresh();
        OnPropertyChanged(nameof(HasAvatarUsage));
    }

    /// <summary>
    /// 化身会话历史里的内联图片张数，供模型选择器那条“换成盲模型会丢图”的警示用
    /// </summary>
    /// <returns>图片张数；化身会话未建或未装载时为 0</returns>
    private int AvatarImageCount() => InlineImageDegrading.CountIn(AvatarSession?.History);

    /// <summary>
    /// 化身会话本体。只查已装载缓存（同 <c>ConversationViewModel.CurrentSession</c>）：
    /// 这是绑定 getter 会走到的路，<see cref="SessionManager.Load"/> 顺带的冷历史卸载会同步写盘
    /// </summary>
    private ChatSession? AvatarSession
    {
        get
        {
            string? id = _status?.AvatarSessionId ?? GroupAvatar.MetaOf(_group.SessionId)?.SessionId;
            return id == null ? null : SessionManager.Instance.GetLoaded(id);
        }
    }
}
