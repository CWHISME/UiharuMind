using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Single.GoalMode;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Tools;

namespace UiharuMind.Core.Tests.Chat;

/// <summary>
/// 单聊目标模式控制器：开启落注入并立刻开跑、轮末按调度排下次唤醒、没进展退避、goal.end 自判结束、
/// 手动结束。跑模型与等时间都换成假的：延迟只记下来，由测试决定什么时候到点；
/// 唤醒轮用假的（登记运行态→补回复→结束），StateChanged 广播让控制器接「一轮收场」
/// </summary>
public class GoalModeControllerTests
{
    private const string TestSubAgentId = "test-pending-sub";
    private readonly List<(TimeSpan Delay, TaskCompletionSource Due)> _delays = [];
    private readonly List<(string SessionId, string Cause)> _wakeCalls = [];
    private readonly List<ETurnOwner> _ownerKinds = []; //每轮唤醒轮登记的归属（ADR 0115）
    private readonly List<GoalModeReceipt> _receipts = [];
    private readonly List<CancellationToken> _wakeTokens = [];
    private TaskCompletionSource? _holdTurn; //非空时唤醒轮卡住，直到放行或被取消
    private readonly GoalModeController _controller;
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private string _stamp = "0";
    private Action<string>? _pendingWorkChanged; //控制器挂上的后台活通知，测试里手动触发
    private bool _endOnNextTurn; //下一轮假装模型调 goal.end
    private string? _endReasonOverride; //goal.end 的 reason 覆盖（默认 done）

    public GoalModeControllerTests()
    {
        GoalModePersistence.Save([]); //清掉别的测试残留，避免 Restore 误恢复
        GoalModePersistence.SaveRecent([]); //清掉别的测试残留的最近设置
        _controller = new GoalModeController(Delay, () => _now, _ => _stamp, WakeTurn,
            handler => _pendingWorkChanged = handler, primary: true);
        _controller.Ended += receipt =>
        {
            lock (_receipts) _receipts.Add(receipt);
        };
    }

    [Fact]
    public async Task Start_InjectsTheGoal_AndImmediatelyRunsTheFirstTurn()
    {
        ChatSession session = NewSession();
        try
        {
            Assert.True(_controller.Start(session, new GoalModeSettings("写一份方案", [Interval30])));
            await Until(() => _wakeCalls.Count == 1);

            ChatMessage? injection = session.History.LastOrDefault(ChatMessageAnnotations.IsGoalModeInjection);
            Assert.NotNull(injection);
            Assert.Contains("写一份方案", injection.Text);
            Assert.Contains($"现在是 {_now:yyyy-MM-dd HH:mm}", injection.Text); // 首轮也知道现在几点
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>注入必须走 SaveAppended 并把新增段广播出去：打开着的窗口靠 HistoryAppended
    /// 实时补画旁白，否则「唤醒的系统消息」要等那一轮跑完对账才出现</summary>
    [Fact]
    public async Task Inject_RaisesHistoryAppended_SoOpenWindowsRepaintImmediately()
    {
        ChatSession session = NewSession();
        try
        {
            List<int> appended = [];
            session.HistoryAppended += appended.Add;

            _controller.Start(session, new GoalModeSettings("写一份方案", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);

            Assert.NotEmpty(appended);
            Assert.Single(session.History, ChatMessageAnnotations.IsGoalModeInjection);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 收场事件<b>晚到</b>：尾巴（<c>RunTurnAsync</c> 的 await 返回处）已经排过下一次唤醒，
    /// 收场才到。判据必须是「这一轮是谁发起的」，不能是「我的尾巴收了没有」——
    /// 从前那版依赖「广播早于尾巴」，晚到就再排一次，退避级数与欠账全乱。
    /// 这条测试是 ADR 0115 的护栏。
    /// </summary>
    [Fact]
    public async Task LateSettle_DoesNotScheduleASecondWake()
    {
        ChatSession session = NewSession();
        try
        {
            GoalModeController controller = new(Delay, () => _now, _ => _stamp,
                (id, cause, owner, token, onStarted) =>
                {
                    _ = token; //这一轮不等令牌：测试只关心收场晚到
                    _wakeCalls.Add((id, cause));
                    // 这一轮先占着，故意延迟放出：收场事件因此晚于尾巴
                    IDisposable scope = SessionManager.Instance.Running.BeginRun(id, owner);
                    onStarted?.Invoke();
                    _ = Task.Run(async () =>
                    {
                        await System.Threading.Tasks.Task.Delay(50);
                        scope.Dispose();
                    });
                    return Task.CompletedTask;
                }, primary: true);

            // 控制器在构造里先订阅，这里后订阅：同一次广播里它先跑、我们后跑，
            // 所以「我们收到」就意味着「它已经处理完这次晚到的收场」
            using ManualResetEventSlim settled = new();
            void OnSettled(string id, ETurnOwner _)
            {
                if (id == session.SessionId) settled.Set();
            }

            SessionManager.Instance.Running.TurnSettled += OnSettled;
            try
            {
                controller.Start(session, new GoalModeSettings("目标", [Interval30]));
                await Until(() => _wakeCalls.Count == 1);
                await Until(() => _delays.Count == 1); //尾巴排的那一次
                Assert.True(settled.Wait(TimeSpan.FromSeconds(5)), "收场事件一直没来");
                Assert.Single(_delays); //晚到的那次没有排出第二次

                controller.End(session.SessionId);
            }
            finally
            {
                SessionManager.Instance.Running.TurnSettled -= OnSettled;
            }
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Start_WhileActive_ReturnsFalse()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);

            Assert.False(_controller.Start(session, new GoalModeSettings("另一个目标")));
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task TurnEnded_SchedulesTheIntervalWake_AndFiresOnDue()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1); //首轮跑完
            await Until(() => _delays.Count == 1); //排上 Interval 30 分钟（首轮没产物不罚退避）
            Assert.Equal(TimeSpan.FromMinutes(30), _delays[0].Delay);

            _stamp = "1"; //第一轮落了新产物
            _delays[0].Due.SetResult(); //到点
            await Until(() => _wakeCalls.Count == 2); //再唤醒一轮
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task NoProgress_DelaysTheWakeByBackoff_ProgressResetsIt()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1);
            //首轮没产物不罚：就是配的 30 分钟
            Assert.Equal(TimeSpan.FromMinutes(30), _delays[0].Delay);

            // 第二轮还是没产物：这才是空转的第一档退避
            _delays[0].Due.SetResult();
            await Until(() => _wakeCalls.Count == 2);
            await Until(() => _delays.Count == 2);
            Assert.Equal(TimeSpan.FromMinutes(30) + GoalModeWakePolicy.DefaultBackoffStart, _delays[1].Delay);

            _stamp = "1"; //这一轮落了新产物
            _delays[1].Due.SetResult();
            await Until(() => _wakeCalls.Count == 3);
            await Until(() => _delays.Count == 3);
            Assert.Equal(TimeSpan.FromMinutes(30), _delays[2].Delay); //有进展：退避归零
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task GoalEnd_Done_EndsTheMode_WithTheSummary()
    {
        ChatSession session = NewSession();
        try
        {
            _endOnNextTurn = true;
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _receipts.Count == 1);

            GoalModeReceipt receipt = _receipts[0];
            Assert.Equal(EGoalModeEndReason.Done, receipt.Reason);
            Assert.Equal("写完了", receipt.Summary);
            Assert.Equal(1, receipt.Turns);
            Assert.Null(_controller.StatusOf(session.SessionId)); //已摘掉
            Assert.NotNull(_controller.LastSettingsOf(session.SessionId)); //最近设置保留，设置弹窗仍能回填
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task GoalEnd_NeedsUser_EndsWithNeedsUserReason()
    {
        ChatSession session = NewSession();
        try
        {
            _endOnNextTurn = true;
            _endReasonOverride = "needs_user";
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _receipts.Count == 1);

            Assert.Equal(EGoalModeEndReason.NeedsUser, _receipts[0].Reason);
            Assert.Equal("需要你拍板", _receipts[0].Summary);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task ManualEnd_EmitsReceipt_AndCancelsThePendingWake()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1);
            await Until(() => _controller.StatusOf(session.SessionId)?.IsRunning == false);

            _controller.End(session.SessionId);
            await Until(() => _receipts.Count == 1);

            GoalModeReceipt receipt = _receipts[0];
            Assert.Equal(EGoalModeEndReason.Manual, receipt.Reason);
            Assert.Equal(1, receipt.Turns);
            //延迟唤醒已取消：到点不再叫
            _delays[0].Due.SetResult();
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Single(_wakeCalls);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task End_KeepsLastSettings_ForTheSetupWindowToRestore()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("写一份方案", [Interval30], true));
            await Until(() => _wakeCalls.Count == 1);

            _controller.End(session.SessionId);
            await Until(() => _receipts.Count == 1);

            GoalModeSettings? last = _controller.LastSettingsOf(session.SessionId);
            Assert.NotNull(last);
            Assert.Equal("写一份方案", last!.Goal);
            Assert.Equal(Interval30, Assert.Single(last.Rules!));
            Assert.True(last.AutoApproveApprovals);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Update_RefreshesLastSettings()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("旧目标", [Interval30], false));
            await Until(() => _wakeCalls.Count == 1);

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings("新目标", AutoApproveApprovals: true)));
            _controller.End(session.SessionId);
            await Until(() => _receipts.Count == 1);

            GoalModeSettings? last = _controller.LastSettingsOf(session.SessionId);
            Assert.Equal("新目标", last!.Goal);
            Assert.True(last.AutoApproveApprovals);
            Assert.Equal(Interval30, Assert.Single(last.Rules!)); //规则没改：最近设置仍保留旧规则
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Start_WithEmptyRules_LastSettingsCarriesTheEffectiveDefault()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", []));
            await Until(() => _wakeCalls.Count == 1);

            Assert.Equal(GoalModeScheduleRule.Default, Assert.Single(_controller.LastSettingsOf(session.SessionId)!.Rules!));
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>最近设置随存档回来：重启后重开设置弹窗仍能看到设过的目标与规则（结束不删）</summary>
    [Fact]
    public async Task Restore_KeepsRecentSettings_ForTheSetupWindowToRestore()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("写一份方案", [Interval30], true));
            await Until(() => _wakeCalls.Count == 1);
            _controller.End(session.SessionId);
            await Until(() => _receipts.Count == 1);

            GoalModeController restored = new(Delay, () => _now, _ => _stamp, WakeTurn, primary: true);
            GoalModeSettings? last = restored.LastSettingsOf(session.SessionId);
            Assert.NotNull(last);
            Assert.Equal("写一份方案", last!.Goal);
            Assert.Equal(Interval30, Assert.Single(last.Rules!));
            Assert.True(last.AutoApproveApprovals);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>恢复进行中的目标模式时同步最近设置：重启前开启、恢复后手动停止的，设置弹窗仍能回填</summary>
    [Fact]
    public void Restore_ActiveMode_SeedsRecentSettings_SoStoppingAfterRestartKeepsThem()
    {
        ChatSession session = NewSession();
        try
        {
            // 模拟重启前开启的目标模式存档（旧代码时代开的，最近设置存档里没有它）
            GoalModePersistence.Save(new List<GoalModeState>
            {
                new(session.SessionId, "写一份方案", [Interval30],
                    StartedAt: _now.AddHours(-2), Turns: 1, ArtifactStamp: _stamp,
                    LastStop: _now.AddHours(-1), BackoffLevel: 0, AutoApproveApprovals: true)
            });

            GoalModeController restored = new(Delay, () => _now, _ => _stamp, WakeTurn, primary: true);
            // 手动停止
            restored.End(session.SessionId);

            GoalModeSettings? last = restored.LastSettingsOf(session.SessionId);
            Assert.NotNull(last);
            Assert.Equal("写一份方案", last!.Goal);
            Assert.Equal(Interval30, Assert.Single(last.Rules!));
            Assert.True(last.AutoApproveApprovals);
        }
        finally
        {
            GoalModePersistence.Save(new List<GoalModeState>());
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>会话删除后，它的最近设置在下次保存（再开一个目标模式）时被滤掉</summary>
    [Fact]
    public void SessionDeleted_RecentSettingIsDropped_OnNextSave()
    {
        ChatSession session = NewSession();
        ChatSession other = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("写一份方案", [Interval30]));
            _controller.End(session.SessionId);
            Assert.NotNull(_controller.LastSettingsOf(session.SessionId));

            SessionManager.Instance.Delete(session.SessionId);
            Assert.NotNull(_controller.LastSettingsOf(session.SessionId)); //删完内存还在，下次保存才清

            _controller.Start(other, new GoalModeSettings("另一个目标", [Interval30])); //触发 SaveRecent
            Assert.Null(_controller.LastSettingsOf(session.SessionId)); //下次保存清掉了
        }
        finally
        {
            _controller.End(other.SessionId);
            SessionManager.Instance.Delete(other.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task WakeNow_WhileWaiting_RunsAnotherTurn()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);
            await Until(() => _controller.StatusOf(session.SessionId)?.IsRunning == false);

            _controller.WakeNow(session.SessionId);
            await Until(() => _wakeCalls.Count == 2);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 唤醒提示带上时间：现在几点、上一次从何时起休眠、已过去多久。
    /// 休眠起点取会话本体自己的记录（<see cref="ChatSession.UpdatedAt"/>），不另存一份
    /// </summary>
    [Fact]
    public async Task WakeNote_TellsNow_TheSleepStart_AndHowLongItSlept()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);
            await Until(() => _controller.StatusOf(session.SessionId)?.IsRunning == false);

            DateTimeOffset sleepStart = _now;
            session.UpdatedAt = sleepStart; // 上一轮结束在这个假时刻
            _now = sleepStart.AddMinutes(90); // 之后歇了 90 分才被唤醒
            _controller.WakeNow(session.SessionId);
            await Until(() => _wakeCalls.Count == 2);

            ChatMessage wake = session.History.Last(x =>
                ChatMessageAnnotations.IsGoalModeInjection(x) && x.Text.Contains("当前目标"));
            Assert.Contains($"现在是 {_now:yyyy-MM-dd HH:mm}", wake.Text);
            Assert.Contains($"上次开始休眠是 {sleepStart:yyyy-MM-dd HH:mm}", wake.Text);
            Assert.Contains("已过去 1 小时 30 分", wake.Text);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Update_Goal_DoesNotInject_NextWakeCarriesTheNewGoal()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("旧目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);
            int injectionsAfterStart = session.History.Count(ChatMessageAnnotations.IsGoalModeInjection);

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings("新目标", AutoApproveApprovals: false)));
            // 改目标不落消息：注入条数不变
            Assert.Equal(injectionsAfterStart, session.History.Count(ChatMessageAnnotations.IsGoalModeInjection));

            // 下次唤醒（WakeNow）带的提醒里是当前目标
            await Until(() => _controller.StatusOf(session.SessionId)?.IsRunning == false);
            _controller.WakeNow(session.SessionId);
            await Until(() => _wakeCalls.Count == 2);
            ChatMessage? wake = session.History.LastOrDefault(x =>
                ChatMessageAnnotations.IsGoalModeInjection(x) && x.Text.Contains("当前目标"));
            Assert.NotNull(wake);
            Assert.Contains("新目标", wake.Text);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task ManualEnd_WhileRunning_CancelsTheTurn_AndEmitsAfterItStops()
    {
        ChatSession session = NewSession();
        try
        {
            _holdTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeTokens.Count == 1);

            _controller.End(session.SessionId);
            Assert.True(_wakeTokens[0].IsCancellationRequested); //正在跑的那一轮收到取消
            await Until(() => _receipts.Count == 1);
            Assert.Equal(EGoalModeEndReason.Manual, _receipts[0].Reason);
        }
        finally
        {
            _holdTurn = null;
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task UpdateRules_WhileWaiting_ReschedulesByTheNewRules()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1);
            await Until(() => _controller.StatusOf(session.SessionId)?.IsRunning == false);

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings(null,
                    [new GoalModeScheduleRule(EGoalScheduleKind.Immediate)], false)));
            await Until(() => _delays.Count == 2);
            //首轮没进展不罚：停即醒就是立刻
            Assert.Equal(TimeSpan.Zero, _delays[1].Delay);
            Assert.Equal(EGoalScheduleKind.Immediate, _controller.StatusOf(session.SessionId)!.Rules.Single().Kind);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public void NotOwner_RefusesToStart()
    {
        ChatSession session = NewSession();
        try
        {
            GoalModeController secondary = new(Delay, () => _now, _ => _stamp, WakeTurn, primary: false);
            Assert.False(secondary.IsOwner);
            Assert.False(secondary.Start(session, new GoalModeSettings("目标", [Interval30])));
            Assert.Empty(_wakeCalls);
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Start_WithAutoApprove_KeepsTheFlag_AndRestoresItAfterRestart()
    {
        ChatSession session = NewSession();
        try
        {
            Assert.True(_controller.Start(session, new GoalModeSettings("目标", [Interval30], AutoApproveApprovals: true)));
            await Until(() => _wakeCalls.Count == 1);

            Assert.True(_controller.StatusOf(session.SessionId)!.AutoApproveApprovals);
            Assert.True(_controller.IsAutoApprove(session.SessionId));
            Assert.False(_controller.IsAutoApprove("不存在的会话"));

            // 重启后恢复：勾选随存档回来（无人值守的那一轮照样自动同意）
            GoalModeController restored = new(Delay, () => _now, _ => _stamp, WakeTurn, primary: true);
            Assert.True(restored.IsAutoApprove(session.SessionId));
            Assert.True(restored.StatusOf(session.SessionId)!.AutoApproveApprovals);
            restored.End(session.SessionId);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 回归（2026-10-25 实机 NRE）：静态初始化里 ctor→Restore→排下次唤醒，而 Task.Delay(0)
    /// 同步完成，到点即触发的那一轮唤醒会整个跑在 ctor 的同步栈里；那时 Instance 字段尚未
    /// 赋值，唤醒轮里重入 GoalModeController.Instance 的 lambda（App 装配的
    /// StreakExemptSource）拿到 null，踩空抛 NRE，那一轮被 SessionWakeTurn 的 catch 吞掉。
    /// 不变量：不管延迟是否同步完成，唤醒轮被调用时构造函数一定已经返回
    /// </summary>
    [Fact]
    public async Task Restore_DueWake_NeverRunsInsideTheConstructor()
    {
        ChatSession session = NewSession();
        try
        {
            // 存档一个「下次唤醒已到期」的目标模式：一小时前停下、30 分钟 interval（idleStreak=0 不退避）。
            // 必须显式 List：Save 收 IReadOnlyList，集合表达式给的 ReadOnlySingleElementList
            // 不在源码生成 JSON 上下文里，序列化会静默失败（只记一条 Save File Error）
            GoalModePersistence.Save(new List<GoalModeState>
            {
                new(session.SessionId, "目标", [Interval30],
                    StartedAt: _now.AddHours(-2), Turns: 1, ArtifactStamp: _stamp,
                    LastStop: _now.AddHours(-1), BackoffLevel: 0)
            });

            bool constructorReturned = false;
            List<bool> sawConstructorReturned = [];
            int delays = 0;
            // 同步完成的延迟：没有异步边界时唤醒轮会整个跑进 ctor（旧行为）。
            // 只让第一次等待同步完成：跑成一轮后尾巴会再排一次，那条永远等不到——否则这里会死循环
            Task DelayOnce(TimeSpan _, CancellationToken __) =>
                ++delays == 1 ? Task.CompletedTask : new TaskCompletionSource().Task;
            GoalModeController restored = new(
                delay: DelayOnce,
                now: () => _now,
                artifactStamp: _ => _stamp,
                wakeTurn: (_, _, _, _, _) =>
                {
                    sawConstructorReturned.Add(constructorReturned);
                    return Task.CompletedTask;
                },
                primary: true);

            constructorReturned = true;
            await Until(() => sawConstructorReturned.Count > 0);
            Assert.All(sawConstructorReturned, Assert.True);
            restored.End(session.SessionId);
        }
        finally
        {
            GoalModePersistence.Save(new List<GoalModeState>());
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    [Fact]
    public async Task Update_TogglesAutoApprove()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _wakeCalls.Count == 1);
            Assert.False(_controller.IsAutoApprove(session.SessionId));

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings(AutoApproveApprovals: true)));
            Assert.True(_controller.IsAutoApprove(session.SessionId));

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings(AutoApproveApprovals: false)));
            Assert.False(_controller.IsAutoApprove(session.SessionId));
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>局部更新：只改目标时自动同意保持原值，不会被缺省覆写</summary>
    [Fact]
    public async Task Update_OnlyGoal_LeavesAutoApproveAlone()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30], AutoApproveApprovals: true));
            await Until(() => _wakeCalls.Count == 1);

            Assert.True(_controller.Update(session.SessionId, new GoalModeSettings("新目标")));
            Assert.Equal("新目标", _controller.StatusOf(session.SessionId)!.Goal);
            Assert.True(_controller.IsAutoApprove(session.SessionId));
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 用户自己发的那一轮跑着时「间隔」到点：不叫、不注入、不计轮；收场后按<b>新的停下</b>重新起算
    /// （间隔的锚点是「停下」，不是墙钟——那时候模型没在睡，补上等于把间隔清零）
    /// </summary>
    [Fact]
    public async Task DueWhileAUserTurnRuns_RestartsTheIntervalFromTheNewStop()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1 && _controller.StatusOf(session.SessionId)?.IsRunning == false);
            int notes = session.History.Count(ChatMessageAnnotations.IsGoalModeInjection);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId)) //用户在跑自己那一轮
            {
                _stamp = "1"; //用户那一轮落了新产物：收场重算时不该再退避
                _delays[0].Due.SetResult();
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeAt == null);

                Assert.Single(_wakeCalls); //没叫
                Assert.Equal(notes, session.History.Count(ChatMessageAnnotations.IsGoalModeInjection)); //没塞提醒
                Assert.Equal(1, _controller.StatusOf(session.SessionId)!.Turns); //没多算一轮
                Assert.False(_controller.StatusOf(session.SessionId)!.WakeOwed); //间隔类不算欠
            }

            await Until(() => _delays.Count == 2);
            Assert.Equal(TimeSpan.FromMinutes(30), _delays[1].Delay); //从新的停下起算，不是 0
            Assert.Single(_wakeCalls);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>会话正被用户那一轮占着时开起目标模式：首轮等它收场，不插进跑着的那一轮</summary>
    [Fact]
    public async Task StartWhileAUserTurnRuns_WaitsForIt()
    {
        ChatSession session = NewSession();
        try
        {
            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                Assert.True(_controller.Start(session, new GoalModeSettings("目标", [Interval30])));
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                Assert.Empty(_wakeCalls);
            }

            await Until(() => _wakeCalls.Count == 1);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>OneShot 到点撞上用户那一轮：还欠着，收场后照跑，不会被当成「已过期」丢掉</summary>
    [Fact]
    public async Task DueWhileBusy_KeepsAOneShotWake()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标",
                [new GoalModeScheduleRule(EGoalScheduleKind.OneShot, FireAt: _now.AddMinutes(10))]));
            await Until(() => _delays.Count == 1);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _delays[0].Due.SetResult(); //到点（此刻就是触发时刻）
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                _now = _now.AddMinutes(30); //用户那一轮一直跑到触发时刻之后才收场
                Assert.Single(_wakeCalls);
            }

            await Until(() => _wakeCalls.Count == 2); //欠着的那次没丢
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>混排：间隔先到点、用户在跑，忙碌窗口又越过了今天那条墙钟时刻——那一次要补</summary>
    [Fact]
    public async Task DueWhileBusy_MixedRules_KeepsTheWallClockMoment()
    {
        ChatSession session = NewSession();
        try
        {
            _now = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            GoalModeScheduleRule interval = new(EGoalScheduleKind.Interval, Interval: TimeSpan.FromMinutes(10));
            GoalModeScheduleRule daily = new(EGoalScheduleKind.Daily, DailyTime: new TimeOnly(9, 30));
            _controller.Start(session, new GoalModeSettings("目标", [interval, daily]));
            await Until(() => _delays.Count == 1);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _delays[0].Due.SetResult(); //间隔那一次到点，用户在跑
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                _now = _now.AddMinutes(40); //那一轮一直跑到 09:40（越过了 09:30）
            }

            await Until(() => _wakeCalls.Count == 2); //墙钟那一次没丢
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>「每天」撞忙：补一次就不再连补，下一次是明天那个时刻。
    /// 到点时按<b>退避后的时刻</b>（触发时刻 + 60s）触发，盯的是窗口起点不能被退避推丢</summary>
    [Fact]
    public async Task Daily_DueWhileBusy_IsCashedOnce_ThenWaitsForTomorrow()
    {
        ChatSession session = NewSession();
        try
        {
            _now = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            _controller.Start(session, new GoalModeSettings("目标",
                [new GoalModeScheduleRule(EGoalScheduleKind.Daily, DailyTime: new TimeOnly(9, 30))]));
            await Until(() => _delays.Count == 1);
            Assert.Equal(TimeSpan.FromMinutes(30), _delays[0].Delay); //触发 09:30，首轮没产物不罚退避

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _now = _now.AddMinutes(31); //到点：此刻已在 09:30 之后
                _delays[0].Due.SetResult();
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                _now = _now.AddMinutes(9); //那一轮跑到 09:40
            }

            await Until(() => _wakeCalls.Count == 2); //补上一轮
            await Until(() => _delays.Count == 2);
            Assert.True(_delays[1].Delay > TimeSpan.FromHours(20)); //不是马上再来一次，等明天
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 一个忙碌窗口跨过两个墙钟时刻：只补一轮（口径写在 ShouldCashOwed），没被单独兑现的那个按自己的规则算
    /// （这里是一次性 10:00：补完那轮后它已过期，不会再来一次）
    /// </summary>
    [Fact]
    public async Task WindowCrossingTwoWallClockMoments_CatchesUpOnlyOnce()
    {
        ChatSession session = NewSession();
        try
        {
            _now = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            GoalModeScheduleRule daily = new(EGoalScheduleKind.Daily, DailyTime: new TimeOnly(9, 30));
            GoalModeScheduleRule oneShot = new(EGoalScheduleKind.OneShot,
                FireAt: new DateTimeOffset(2026, 5, 10, 10, 0, 0, TimeSpan.Zero));
            _controller.Start(session, new GoalModeSettings("目标", [daily, oneShot]));
            await Until(() => _delays.Count == 1);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _now = _now.AddMinutes(31); //09:31 到点（09:30 + 退避 60s）
                _delays[0].Due.SetResult();
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                _now = _now.AddMinutes(59); //那一轮一直跑到 10:30，越过了 09:30 与 10:00
            }

            await Until(() => _wakeCalls.Count == 2); //只补一轮
            await Until(() => _delays.Count == 2);
            Assert.True(_delays[1].Delay > TimeSpan.FromHours(20)); //不会为了 10:00 那笔再补；下一次是明天 09:30
            Assert.Equal(2, _wakeCalls.Count);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>「立即」撞忙：不记欠账，收场按新的停下重算——那一刻该醒的照样醒</summary>
    [Fact]
    public async Task Immediate_DueWhileBusy_StillWakesAfterTheTurn()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [new GoalModeScheduleRule(EGoalScheduleKind.Immediate)]));
            await Until(() => _delays.Count == 1);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _delays[0].Due.SetResult();
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeAt == null);
                Assert.Single(_wakeCalls);
                Assert.False(_controller.StatusOf(session.SessionId)!.WakeOwed); //不记欠账
            }

            await Until(() => _delays.Count == 2); //收场按新停下重排
            _delays[1].Due.SetResult();
            await Until(() => _wakeCalls.Count == 2); //还是「停下即醒」
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>等待期间用户按了「立即唤醒」而会话正忙：不白按，记成欠着，那一轮收场就补</summary>
    [Fact]
    public async Task WakeNow_WhileAUserTurnRuns_IsCashedWhenItEnds()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1 && _controller.StatusOf(session.SessionId)?.IsRunning == false);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _controller.WakeNow(session.SessionId);
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                Assert.Single(_wakeCalls);
            }

            await Until(() => _wakeCalls.Count == 2);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>欠着的时候改了规则：旧规则的那笔欠账作废，收场按新规则排，不拿旧时刻去补一轮</summary>
    [Fact]
    public async Task UpdateRules_WhileOwed_DropsTheOldMoment()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标",
                [new GoalModeScheduleRule(EGoalScheduleKind.OneShot, FireAt: _now.AddMinutes(10))]));
            await Until(() => _delays.Count == 1);

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _delays[0].Due.SetResult();
                await Until(() => _controller.StatusOf(session.SessionId)?.WakeOwed == true);
                Assert.True(_controller.Update(session.SessionId, new GoalModeSettings(null, [Interval30], null)));
            }

            await Until(() => _delays.Count >= 3); //改规则时排一次、收场时再排一次
            Assert.Single(_wakeCalls); //旧时刻没有被拿去补一轮
            Assert.False(_controller.StatusOf(session.SessionId)!.WakeOwed);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>
    /// 唤醒轮没真占上会话（下游的 TryBeginRun 被拒 / 本体读不回来）：轮数退回去、欠账原样还回来，
    /// 下一次收场照样会补；首轮目标交代也等到真跑起来才落
    /// </summary>
    [Fact]
    public async Task WakeTurnNotStarted_RollsBackTheTurn_AndKeepsTheOwedWake()
    {
        ChatSession session = NewSession();
        bool canStart = false; //下游这一轮能不能占上
        GoalModeController controller = new(Delay, () => _now, _ => _stamp,
            (id, cause, owner, _, onStarted) =>
            {
                _wakeCalls.Add((id, cause));
                if (canStart) onStarted?.Invoke();
                return Task.CompletedTask;
            }, primary: true);
        try
        {
            Assert.True(controller.Start(session, new GoalModeSettings("目标",
                [new GoalModeScheduleRule(EGoalScheduleKind.OneShot, FireAt: _now.AddMinutes(10))])));
            await Until(() => _delays.Count == 1);
            Assert.Empty(session.History.Where(ChatMessageAnnotations.IsGoalModeInjection)); //没跑成就不落交代
            Assert.Equal(0, controller.StatusOf(session.SessionId)!.Turns); //首轮不算

            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
                _delays[0].Due.SetResult(); //到点撞忙
                await Until(() => controller.StatusOf(session.SessionId)?.WakeOwed == true);
                _now = _now.AddMinutes(15); //那一轮一直跑到一次性时刻之后
            }

            // 收场补一次，但下游仍然没占上：轮数退回去、账又被还回来
            await Until(() => _wakeCalls.Count == 2);
            await Until(() => controller.StatusOf(session.SessionId)?.WakeOwed == true);
            Assert.Equal(0, controller.StatusOf(session.SessionId)!.Turns);

            // 下游能跑了：再走一次收场，欠着的那次补上
            canStart = true;
            using (SessionManager.Instance.Running.BeginRun(session.SessionId))
            {
            }

            await Until(() => controller.StatusOf(session.SessionId)!.Turns == 1);
            Assert.False(controller.StatusOf(session.SessionId)!.WakeOwed);
            Assert.Single(session.History.Where(ChatMessageAnnotations.IsGoalModeInjection)); //目标交代终于落了
        }
        finally
        {
            controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>默认空闲规则：没有后台活时，停下 30 秒后唤醒（首轮没产物不罚退避）</summary>
    [Fact]
    public async Task IdleRule_NoPendingWork_WakesThirtySecondsAfterStop()
    {
        ChatSession session = NewSession();
        try
        {
            _controller.Start(session, new GoalModeSettings("目标", [GoalModeScheduleRule.Default]));
            await Until(() => _delays.Count == 1);
            Assert.Equal(GoalModeWakePolicy.DefaultIdleDelay, _delays[0].Delay);

            _delays[0].Due.SetResult();
            await Until(() => _wakeCalls.Count == 2);
        }
        finally
        {
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>到点还有子代理 / 后台任务就不唤醒、不记欠账、不轮询；等清空通知起 30 秒再叫</summary>
    [Fact]
    public async Task IdleRule_PendingWork_DefersUntilNotifiedClear()
    {
        ChatSession session = NewSession();
        try
        {
            SetPendingWork(session.SessionId, true);
            _controller.Start(session, new GoalModeSettings("目标", [GoalModeScheduleRule.Default]));
            await Until(() => _delays.Count == 1);

            _delays[0].Due.SetResult(); //到点，后台还占着
            await Until(() => _controller.StatusOf(session.SessionId)?.WakeAt == null);
            Assert.Equal(1, _wakeCalls.Count);
            Assert.Equal(1, _delays.Count); //没有轮询
            Assert.False(_controller.StatusOf(session.SessionId)!.WakeOwed);

            _pendingWorkChanged!(session.SessionId); //通知来了，但还有别的活没交回
            Assert.Equal(1, _delays.Count);
            Assert.Equal(1, _wakeCalls.Count);

            SetPendingWork(session.SessionId, false);
            _pendingWorkChanged!(session.SessionId); //清空：从这一刻重新起算
            await Until(() => _delays.Count == 2);
            // 30 秒从清空起算；首轮没产物不罚退避
            Assert.Equal(GoalModeWakePolicy.DefaultIdleDelay, _delays[1].Delay);

            _delays[1].Due.SetResult();
            await Until(() => _wakeCalls.Count == 2);
        }
        finally
        {
            SetPendingWork(session.SessionId, false);
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>空闲那次被后台活挡下时，等待期间越过的一次性规则仍要记欠账，不能被吞掉</summary>
    [Fact]
    public async Task IdleRule_BlockedWake_StillOwesTheMissedWallClockRule()
    {
        ChatSession session = NewSession();
        try
        {
            DateTimeOffset oneShot = _now.AddSeconds(50);
            SetPendingWork(session.SessionId, true);
            _controller.Start(session, new GoalModeSettings("目标",
                [new GoalModeScheduleRule(EGoalScheduleKind.OneShot, FireAt: oneShot), GoalModeScheduleRule.Default]));
            await Until(() => _delays.Count == 1);

            _now = oneShot.AddSeconds(10); //等待期间越过那次墙钟触发
            _delays[0].Due.SetResult();
            await Until(() => _controller.StatusOf(session.SessionId)?.WakeAt == null);
            Assert.True(_controller.StatusOf(session.SessionId)!.WakeOwed);
        }
        finally
        {
            SetPendingWork(session.SessionId, false);
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    /// <summary>统一口径：后台活挡下任何规则，间隔规则也不在忙碌时开跑，等清空通知重排</summary>
    [Fact]
    public async Task IntervalRule_BlockedByPendingWork_DefersUntilNotifiedClear()
    {
        ChatSession session = NewSession();
        try
        {
            SetPendingWork(session.SessionId, true);
            _controller.Start(session, new GoalModeSettings("目标", [Interval30]));
            await Until(() => _delays.Count == 1);

            _delays[0].Due.SetResult(); //到点，后台还占着
            await Until(() => _controller.StatusOf(session.SessionId)?.WakeAt == null);
            Assert.Equal(1, _wakeCalls.Count); //没开跑
            Assert.Equal(1, _delays.Count); //没轮询
            Assert.False(_controller.StatusOf(session.SessionId)!.WakeOwed); //间隔规则无墙钟时刻，不欠账

            SetPendingWork(session.SessionId, false);
            _pendingWorkChanged!(session.SessionId); //清空：重新排下一次
            await Until(() => _delays.Count == 2);
            _delays[1].Due.SetResult();
            await Until(() => _wakeCalls.Count == 2);
        }
        finally
        {
            SetPendingWork(session.SessionId, false);
            _controller.End(session.SessionId);
            SessionManager.Instance.Delete(session.SessionId);
        }
    }

    private static GoalModeScheduleRule Interval30 => new(EGoalScheduleKind.Interval, Interval: TimeSpan.FromMinutes(30));

    private ChatSession NewSession() => SessionManager.Instance.StartNewSession(new CharacterData { CharacterName = "目标会话" });

    // 开关真实后台活登记：到点判据改走静态 PendingWork.Has，测试也得登记到同一处
    private static void SetPendingWork(string parentId, bool pending)
    {
        if (pending) BackgroundSubAgentDispatcher.AddPendingTurn(parentId, TestSubAgentId);
        else BackgroundSubAgentDispatcher.RemovePendingTurn(parentId, TestSubAgentId);
    }

    // 模拟跑一轮：登记运行态、补一条模型回复（可选带 goal.end 调用）、结束——
    // StateChanged 广播让控制器接「一轮收场」再排下次唤醒。注入与真实 SessionWakeTurn 同口径：
    // 抢到会话之后才执行 onStarted
    private async Task WakeTurn(string sessionId, string cause, ETurnOwner owner, CancellationToken token,
        Action? onStarted)
    {
        _wakeCalls.Add((sessionId, cause));
        _ownerKinds.Add(owner);
        _wakeTokens.Add(token);
        ChatSession? session = SessionManager.Instance.Load(sessionId);
        using (SessionManager.Instance.Running.BeginRun(sessionId, ETurnOwner.GoalMode))
        {
            onStarted?.Invoke();
            if (_holdTurn is { } hold)
            {
                await hold.Task.WaitAsync(token).ContinueWith(_ => { });
                if (token.IsCancellationRequested) return; //被结束取消：这一轮没跑成
            }

            if (session != null)
            {
                if (_endOnNextTurn)
                {
                    session.History.Add(EndGoalCall(_endReasonOverride ?? "done"));
                    session.Save();
                }
                else
                {
                    session.AddGeneratedAssistantMessage("继续推进目标");
                }
            }
        }

        _endOnNextTurn = false;
        _endReasonOverride = null;
    }

    // 模型调 ExCall name="goal.end" 的历史形态（FindEndRequest 从历史里认它）
    private static ChatMessage EndGoalCall(string reason) => new(ChatRole.Assistant,
        [new FunctionCallContent("goal-end-call", ExtensionCalls.CallName,
            new Dictionary<string, object?>
            {
                ["name"] = "goal.end",
                ["args"] = new Dictionary<string, object?>
                {
                    ["reason"] = reason,
                    ["summary"] = reason == "needs_user" ? "需要你拍板" : "写完了",
                },
            })]);

    private Task Delay(TimeSpan delay, CancellationToken token)
    {
        TaskCompletionSource due = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _delays.Add((delay, due));
        return due.Task;
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }
}
