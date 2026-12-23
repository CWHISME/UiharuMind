using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 实时会话与会话视图模型之间的窄口：只提交文本、读回复句段、打断、问审批待决。
/// 不持有状态机、不碰音频；由 VM 侧实现，实时服务只经这个口调用。
/// </summary>
public interface IRealtimeVoiceBinding
{
    /// <summary>
    /// 把识别到的文本作为一条用户消息提交：只负责「发起」，不等整轮 Agent（LLM 流 + 工具 + 审批）结束就返回，
    /// 失败在实现内部记日志。调用方据此可以立刻开始读本轮回复。
    /// </summary>
    Task SubmitAsync(string text, CancellationToken cancellationToken);

    /// <summary>逐个念出本轮新出现的助手句段；句段完整才交出，回复结束流式结束</summary>
    IAsyncEnumerable<string> ReadSpokenChunksAsync(CancellationToken cancellationToken);

    /// <summary>打断仍在跑的 Agent 轮（已结束则空操作）</summary>
    Task InterruptTurnAsync();

    /// <summary>当前是否有待用户处理的审批卡</summary>
    bool IsApprovalPending { get; }

    /// <summary>本轮助手回复的首个正文到达（用于 ttft 指标：提交 → LLM 首 token），每轮只触发一次</summary>
    event Action? FirstTokenArrived;

    /// <summary>本会话能否进入实时（群聊/角色身份/生成中等由宿主判定）</summary>
    bool CanStartVoice(out string? reason);

    /// <summary>本轮回复音色（角色声音）；null 用 provider 默认</summary>
    SpeechStyle? ReplyStyle { get; }

    /// <summary>忙态插话唤醒词（当前角色名）；null 表示没有，退回静音探针</summary>
    string? VoiceWakeWord => null;
}

/// <summary>启动实时语音的结果</summary>
/// <param name="Success">是否成功进入实时</param>
/// <param name="Reason">失败原因（本地化文案）；成功为 null</param>
public sealed record RealtimeStartResult(bool Success, string? Reason = null)
{
    /// <summary>成功</summary>
    public static RealtimeStartResult Ok { get; } = new(true);

    /// <summary>失败</summary>
    public static RealtimeStartResult Fail(string reason) => new(false, reason);
}

/// <summary>全局唯一的实时语音入口：闸门、就绪检查、启动/停止、对外状态事件</summary>
public interface IRealtimeVoiceService
{
    /// <summary>当前状态</summary>
    ERealtimeVoiceState State { get; }

    /// <summary>是否正在进行</summary>
    bool IsActive { get; }

    /// <summary>
    /// 这份绑定是不是当前正在承载会话的那一份。宿主（会话视图模型）切走时据此判断该不该退出实时：
    /// 回话去的是进入实时的那个会话，跟着它的视图走。
    /// </summary>
    /// <param name="binding">调用方自己造的那份绑定</param>
    /// <returns>是当前实时的宿主为 true</returns>
    bool IsHosting(IRealtimeVoiceBinding binding);

    /// <summary>当前音量（0..1）</summary>
    double Level { get; }

    /// <summary>听到的文字（字幕）</summary>
    string HeardText { get; }

    /// <summary>状态变化</summary>
    event Action? StateChanged;

    /// <summary>音量变化（约 50 ms 节流）</summary>
    event Action<double>? LevelChanged;

    /// <summary>字幕变化</summary>
    event Action<string>? TranscriptChanged;

    /// <summary>首次降级的轻提示（简化 VAD / 整段识别 / 整句合成）</summary>
    event Action<string>? Notice;

    /// <summary>能否启动实时；不能时给出原因文案</summary>
    bool CanStart(out string? reason);

    /// <summary>启动实时会话</summary>
    Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding binding, CancellationToken cancellationToken);

    /// <summary>停止实时会话（不取消仍在跑的 Agent 轮）</summary>
    Task StopAsync();

    /// <summary>手动立刻提交当前话轮</summary>
    Task RequestCommit();

    /// <summary>手动打断当前回复</summary>
    Task RequestInterrupt();

    /// <summary>立刻发送当前话轮：Listening 直接提交；Thinking/Speaking 则打断并以忙态收集到的语音开新话轮提交</summary>
    Task RequestForceSend();
}
