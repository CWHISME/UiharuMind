using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.Assembly;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 生产忙闲探针：从运行会话表 + 已派出未交回的子会话反查占用的模型（ADR 0114）。
/// 中间那条是 P1 的回归——Dispatch 同步置位、BeginRun 异步发生，只看 ActiveSessions 会漏。
/// 会话 id 与模型名都用本类独占的前缀：真实 SessionManager 是全局单例、xUnit 跨类并行，
/// 用通用名会被别的测试带忙或带闲，断言就不可信。
/// </summary>
public class SubAgentModelBusyProbeTests
{
    private const string Prefix = "busyprobe-";

    [Fact]
    public void BusyModels_RunningSession_IsBusy()
    {
        string sessionId = Prefix + "running";
        string model = Prefix + "model-running";
        Add(sessionId, model);
        try
        {
            using (SessionManager.Instance.Running.BeginRun(sessionId))
            {
                Assert.Contains(model, SessionModelBusyProbe.Instance.BusyModels());
            }

            Assert.DoesNotContain(model, SessionModelBusyProbe.Instance.BusyModels());
        }
        finally
        {
            SessionManager.Instance.Delete(sessionId);
        }
    }

    [Fact]
    public void BusyModels_DispatchedButNotStarted_IsBusy()
    {
        string sessionId = Prefix + "not-started";
        string model = Prefix + "model-not-started";
        Add(sessionId, model, reportPending: true);
        try
        {
            // 没有 BeginRun：Dispatch 之后、Task.Run 里 BeginRun 之前的那段窗口
            Assert.DoesNotContain(sessionId,
                SessionManager.Instance.Running.ActiveSessions().Select(x => x.Key));
            Assert.Contains(model, SessionModelBusyProbe.Instance.BusyModels());
        }
        finally
        {
            SessionManager.Instance.Delete(sessionId);
        }
    }

    [Fact]
    public void BusyModels_IdleSession_IsNotBusy()
    {
        string sessionId = Prefix + "idle";
        string model = Prefix + "model-idle";
        Add(sessionId, model);
        try
        {
            Assert.DoesNotContain(model, SessionModelBusyProbe.Instance.BusyModels());
        }
        finally
        {
            SessionManager.Instance.Delete(sessionId);
        }
    }

    [Fact]
    public void BusyModels_SessionWithoutModel_IsSkipped()
    {
        string sessionId = Prefix + "no-model";
        string stray = Prefix + "stray-name"; //探针不该把 null 名翻成空串或别的名字
        Add(sessionId, null, reportPending: true);
        try
        {
            IReadOnlySet<string> busy = SessionModelBusyProbe.Instance.BusyModels();
            Assert.DoesNotContain(sessionId, busy);
            Assert.DoesNotContain(stray, busy);
        }
        finally
        {
            SessionManager.Instance.Delete(sessionId);
        }
    }

    private static void Add(string sessionId, string? model, bool reportPending = false) =>
        SessionManager.Instance.Add(new ChatSession
        {
            SessionId = sessionId,
            SessionModelName = model,
            BackgroundReportPending = reportPending,
        });
}
