using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Core;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Group;

/// <summary>
/// 群的右栏成员列表：按发言顺序列出成员，点开是他自己的会话（成员是真会话）。
/// 装载后由 <see cref="MarkSpeaking"/> 跟着调度器的发言人变化刷新，不重建实例。
/// 顶上是调度设置与主持人，改了即写回群壳：调度下一波起生效，主持人写在各成员的系统提示
/// 场景段里，各自下一轮开跑时重建装配生效。名单也能改：加人、移出、加回、调整发言顺序。
/// </summary>
/// <summary>
/// 群的右栏成员列表：按发言顺序列出成员，点开是他自己的会话（ADR 0046 决策 1：成员是真会话）。
/// 装载后由 <see cref="MarkSpeaking"/> 跟着调度器的发言人变化刷新，不重建实例。
/// 顶上是调度设置与主持人，改了即写回群壳：调度下一波起生效（ADR 0049 决策 1），
/// 主持人写在各成员的系统提示场景段里，各自下一轮开跑时重建装配生效（ADR 0048）。
/// 名单也能改：加人、移出、加回、调整发言顺序（ADR 0046 修订「建群之后增删成员」）。名单是构造时的快照，
/// 改了由群视图按 <see cref="GroupMembership.RosterChanged"/> 换一份新的
/// </summary>
public sealed partial class GroupMembersViewData : ObservableObject
{
    private readonly ChatSession _group;
    private readonly GroupChangePrompts _prompts;
    private GroupHostChoice _selectedHost;

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="group">群壳会话</param>
    /// <param name="prompts">改群前的两道关（空闲、跑过先确认）</param>
    internal GroupMembersViewData(ChatSession group, GroupChangePrompts prompts)
    {
        _group = group;
        _prompts = prompts;
        GroupRoster roster = GroupRoster.Of(group);
        int last = roster.Present.Count - 1;
        Members = roster.Present
            .Select((x, i) => new GroupMemberItem(x.Meta, x.SessionId == group.GroupHostSessionId,
                item => _ = RemoveAsync(item), Move)
            {
                CanMoveUp = i > 0,
                CanMoveDown = i < last,
            })
            .ToList();
        FormerMembers = roster.Former
            .Select(x => new GroupFormerMemberItem(x.Meta, character => _ = AddAsync(character)))
            .ToList();
        foreach (GroupMemberItem member in Members) member.Usage.PropertyChanged += OnMemberUsageChanged;
        HostOptions = [new GroupHostChoice(null, Loc.Text(LangKey.GroupHostNone)),
            ..Members.Select(x => new GroupHostChoice(x.SessionId, x.Name))];
        _selectedHost = HostOptions.FirstOrDefault(x => x.SessionId == group.GroupHostSessionId) ?? HostOptions[0];
        Schedule = new GroupScheduleViewData(group.GroupScheduleMode, group.GroupStopPolicy, schedule =>
        {
            group.GroupScheduleMode = schedule.Mode;
            group.GroupStopPolicy = schedule.StopPolicy;
            group.SaveMeta(touchUpdatedAt: false);
        });
    }

    /// <summary>成员，顺序即发言顺序</summary>
    public IReadOnlyList<GroupMemberItem> Members { get; }

    /// <summary>已退出的成员：会话留着，可点开看、可加回</summary>
    public IReadOnlyList<GroupFormerMemberItem> FormerMembers { get; }

    /// <summary>有没有退群的人（「已退出」区据此显隐）</summary>
    public bool HasFormerMembers => FormerMembers.Count > 0;

    /// <summary>「已退出」区的标题</summary>
    public string FormerMembersTitle => Loc.Text(LangKey.GroupFormerMembersFormat, FormerMembers.Count);

    /// <summary>调度设置</summary>
    public GroupScheduleViewData Schedule { get; }

    /// <summary>全群累计 token（各成员会话累计输入 + 输出之和，方案 v6 §3.4 成本可见）；没花过为空</summary>
    public string TotalCostLine
    {
        get
        {
            long total = Members.Sum(x => x.Usage.SpentTokens);
            return total > 0 ? string.Format(Loc.Text(LangKey.GroupTotalCostFormat), TurnUsageLedger.Format(total)) : "";
        }
    }

    /// <summary>有没有累计可显示</summary>
    public bool HasTotalCost => Members.Any(x => x.Usage.HasCost);

    /// <summary>主持人可选项：「无」+ 各成员</summary>
    public IReadOnlyList<GroupHostChoice> HostOptions { get; }

    /// <summary>
    /// 当前主持人。用户在下拉里亲手选定（关下拉提交，见面板后台代码）才走到这里：
    /// 跑过的群先确认再写回群壳，成员名字旁的徽章跟着挪。
    /// 下拉的选中是单向显示，切会话/模板重建时控件的抖动到不了这里。
    /// </summary>
    public GroupHostChoice? SelectedHost
    {
        get => _selectedHost;
        set
        {
            // 下拉重建模板时会先推一次 null，不当成「改成无」。
            // 身份只认 SessionId：同一个人改名后选项实例换了名字，记录相等会误判成「换人」。
            if (value == null || value.SessionId == _selectedHost.SessionId) return;
            // 推回来的是落盘真相（取消时的回滚、模板重建时的抖动）：静默对齐，不弹确认。
            // 否则取消那次回推会被当成又一次换主持人，弹窗套弹窗。
            if (value.SessionId == _group.GroupHostSessionId)
            {
                AlignHostChoice(value.SessionId);
                return;
            }
            GroupHostChoice previous = _selectedHost;
            _selectedHost = LiveChoice(value.SessionId);
            OnPropertyChanged();
            // 还没跑过的群没有缓存可失效，直接写回，不弹确认。
            // 跑没跑过问落盘真相：成员行的累计是异步预演后才填上，刚打开那一会儿全是 0。
            if (!GroupChangePrompts.HasRun(_group)) ApplyHost(value);
            else _ = ConfirmHostChangeAsync(previous, value);
        }
    }

    /// <summary>
    /// 换主持人要改写全员系统提示，各自下一轮整个上下文按全价重算（前缀缓存失效），所以先确认。
    /// 下拉绑定是同步的、弹窗是异步的：先让框里显示新值，取消再推回去。
    /// </summary>
    private async Task ConfirmHostChangeAsync(GroupHostChoice previous, GroupHostChoice next)
    {
        bool confirmed = await _prompts.ConfirmIfRunAsync(true,
            Loc.Text(LangKey.GroupHostChangeConfirm, next.Name));
        // 弹窗期间用户又换了一次：以最新那次为准，这次什么都不做（那次有自己的确认）
        if (_selectedHost.SessionId != next.SessionId) return;
        if (!confirmed)
        {
            AlignHostChoice(previous.SessionId);
            return;
        }

        ApplyHost(next);
    }

    /// <summary>把下拉与徽章都对齐到指定的主持人（落盘真相或取消回滚），不写盘不弹窗</summary>
    /// <param name="hostSessionId">主持人的成员会话标识；null 为无主持人</param>
    private void AlignHostChoice(string? hostSessionId)
    {
        _selectedHost = LiveChoice(hostSessionId);
        OnPropertyChanged(nameof(SelectedHost));
        foreach (GroupMemberItem member in Members) member.IsHost = member.SessionId == hostSessionId;
    }

    /// <summary>取当前选项列表里的那一份（同 SessionId）：下拉绑定的选中项必须是列表里的实例</summary>
    /// <param name="hostSessionId">主持人的成员会话标识；null 为无主持人</param>
    /// <returns>列表里的对应项；找不到回「无」</returns>
    private GroupHostChoice LiveChoice(string? hostSessionId) =>
        HostOptions.FirstOrDefault(x => x.SessionId == hostSessionId) ?? HostOptions[0];

    private void ApplyHost(GroupHostChoice value)
    {
        _group.GroupHostSessionId = value.SessionId;
        _group.SaveMeta(touchUpdatedAt: false);
        _selectedHost = LiveChoice(value.SessionId);
        OnPropertyChanged(nameof(SelectedHost));
        foreach (GroupMemberItem member in Members) member.IsHost = member.SessionId == value.SessionId;
    }

    /// <summary>加人：打开挑人弹窗</summary>
    [RelayCommand]
    private Task AddMembers() => AddAsync(null);

    /// <summary>
    /// 加人或加回。群在跑也能加（ADR 0046 修订）：正在说的人下一轮才知道新人，确认里明说。
    /// 挑完先确认，要摘要就请一位成员写（写不成按不补）
    /// </summary>
    private async Task AddAsync(CharacterData? preselected)
    {
        if (await GroupAddMembersWindow.ShowAsync(_group, preselected) is not { } request) return;

        string names = string.Join(Loc.Text(LangKey.GroupSpeakerSeparator), request.Members.Select(x => x.CharacterName));
        string confirm = GroupChangePrompts.WithCacheNote(true, Loc.Text(LangKey.GroupAddConfirmFormat, names));
        bool running = GroupChatCoordinator.Instance.IsRunning(_group.SessionId);
        if (running) confirm += "\n\n" + Loc.Text(LangKey.GroupAddWhileRunningNote);
        if (!await _prompts.ConfirmIfRunAsync(HasTotalCost || running, confirm)) return;

        GroupRoster roster = GroupRoster.Of(_group);
        List<(CharacterData Character, string? ModelName, ChatSession? Former)> picks = request.Members
            .Select((character, i) => (character, request.ModelNames[i],
                roster.FormerOf(character.CharacterId) is { } former
                    ? SessionManager.Instance.Load(former.SessionId)
                    : null))
            .ToList();
        GroupBackfill joiner = request.Backfill == EGroupBackfill.Full ? GroupBackfill.Full : GroupBackfill.None;
        GroupBackfill returner = joiner;
        if (request.Backfill == EGroupBackfill.Summary)
        {
            if (picks.Any(x => x.Former == null)) joiner = await WriteBriefingAsync(returning: false);
            if (picks.Any(x => x.Former != null)) returner = await WriteBriefingAsync(returning: true);
        }

        foreach ((CharacterData character, string? modelName, ChatSession? former) in picks)
        {
            if (former != null)
            {
                former.SessionModelName = modelName;
                GroupMembership.Admit(_group, former, returner);
            }
            else
            {
                GroupMembership.Join(_group, character, modelName, joiner);
            }
        }
    }

    private async Task<GroupBackfill> WriteBriefingAsync(bool returning)
    {
        if (GroupMembership.PickBriefingWriter(_group, id => SessionManager.Instance.Load(id)) is { } writer)
            _prompts.Notify(Loc.Text(LangKey.GroupBriefingWriting, writer.CharacterData.CharacterName));
        if (await GroupMembership.WriteBriefingAsync(_group, returning) is { } briefing) return briefing;

        _prompts.Notify(Loc.Text(LangKey.GroupBriefingFailed), MessageSeverity.Warning);
        return GroupBackfill.None;
    }

    /// <summary>
    /// 移出一位：会话留在「已退出」里。一定确认（这是个动作，不只是缓存的事），跑过的群再补一句代价
    /// </summary>
    private async Task RemoveAsync(GroupMemberItem item)
    {
        if (Members.Count <= GroupMembership.MinMembers)
        {
            _prompts.Notify(Loc.Text(LangKey.GroupRemoveLastMember), MessageSeverity.Warning);
            return;
        }

        if (!_prompts.EnsureIdle(_group)) return;
        string message = Loc.Text(LangKey.GroupRemoveConfirm, item.Name);
        if (item.IsHost) message += "\n" + Loc.Text(LangKey.GroupRemoveHostNote);
        if (!await _prompts.ConfirmAsync(HasTotalCost, message)) return;
        if (!_prompts.EnsureIdle(_group)) return;
        if (SessionManager.Instance.Load(item.SessionId) is not { } member) return;

        if (GroupMembership.Remove(_group, member) == EGroupRosterEdit.Busy)
            _prompts.Notify(Loc.Text(LangKey.GroupEditBusy), MessageSeverity.Warning);
    }

    /// <summary>
    /// 挪发言顺序：不动系统提示（场景段按入群先后列人），不必确认。
    /// 成员私聊不影响顺序，只有跑着一波时改不动
    /// </summary>
    private void Move(GroupMemberItem item, int offset)
    {
        if (GroupMembership.Move(_group, item.SessionId, offset) == EGroupRosterEdit.Busy)
            _prompts.Notify(Loc.Text(LangKey.GroupEditBusy), MessageSeverity.Warning);
    }

    /// <summary>
    /// 把「正在说」标到对应成员上（并行时可能几位同时）；传空则全部熄灭。
    /// 每次发言人变化都顺带刷新占用：成员跑完一轮，<see cref="ChatSession.LastInputTokens"/> 落盘，
    /// 列表跟着更新，不再是建群时的那口初始值
    /// </summary>
    /// <param name="speakerSessionIds">正在发言的成员会话</param>
    public void MarkSpeaking(IReadOnlyCollection<string> speakerSessionIds)
    {
        foreach (GroupMemberItem member in Members) member.IsSpeaking = speakerSessionIds.Contains(member.SessionId);
        foreach (GroupMemberItem member in Members) member.RefreshUsage();
    }

    /// <summary>
    /// 从运行态登记处重读各成员在不在跑、是不是卡在审批上。群轮与私聊轮都由 TurnDriver 登记，
    /// 在跑却不在发言人里的，就是在他自己的窗口里私聊
    /// </summary>
    public void RefreshRunStates()
    {
        foreach (GroupMemberItem member in Members)
        {
            ESessionRunState state = SessionManager.Instance.Running.StateOf(member.SessionId);
            member.IsRunning = state != ESessionRunState.Idle;
            member.IsAwaitingApproval = state == ESessionRunState.AwaitingApproval;
            // 又开始跑了：上一轮那句「没接上」该撤了，换成正在说的标
            if (member.IsRunning) member.MarkTurnOutcome(false);
        }
    }

    /// <summary>
    /// 某位成员这一轮收场了（来自后台线程的失败/恢复信号）：在他那一行标一句「网络失败」，跑成了就撤标。
    /// 只标不落盘——下一轮开跑或重开会话就没了，这不是要留档的结论
    /// </summary>
    /// <param name="sessionId">成员会话标识</param>
    /// <param name="failed">这一轮是不是整轮没跑成</param>
    public void MarkTurnOutcome(string sessionId, bool failed) =>
        Members.FirstOrDefault(x => x.SessionId == sessionId)?.MarkTurnOutcome(failed);

    /// <summary>
    /// 某位成员刚报了一次用量：只刷他那一行
    /// </summary>
    /// <param name="sessionId">成员会话标识</param>
    public void RefreshUsageOf(string sessionId) => Members.FirstOrDefault(x => x.SessionId == sessionId)?.RefreshUsage();

    /// <summary>某位成员名下在跑的后台任务有增减：只刷他那一行</summary>
    /// <param name="sessionId">任务所属会话</param>
    public void RefreshBackgroundTaskOf(string sessionId) =>
        Members.FirstOrDefault(x => x.SessionId == sessionId)?.RefreshBackgroundTasks();

    /// <summary>重读每位成员名下在跑的后台任务（右栏装载时刷一遍，建群后起的任务由 <see cref="RefreshBackgroundTaskOf"/> 续刷）</summary>
    public void RefreshBackgroundTasks()
    {
        foreach (GroupMemberItem member in Members) member.RefreshBackgroundTasks();
    }

    /// <summary>
    /// 这个会话是不是本群成员
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>是成员为 true</returns>
    public bool Contains(string sessionId) => Members.Any(x => x.SessionId == sessionId);

    private void OnMemberUsageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionUsageStats.SpentTokens)) return;
        OnPropertyChanged(nameof(TotalCostLine));
        OnPropertyChanged(nameof(HasTotalCost));
    }
}
