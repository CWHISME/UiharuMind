using System.Text.Json.Serialization;
using UiharuMind.Core.Configs;

namespace UiharuMind.Core.AI.Audio;

/// <summary>实时语音对话的判停/VAD/回退参数。设置页只暴露响应快慢三档（<see cref="CommitSilencePreset"/>），其余供配置文件手调。</summary>
public class RealtimeVoiceSettingConfig : TConfigBase<RealtimeVoiceSettingConfig>
{
    /// <summary>提交静音档位：快 600 / 均衡 900 / 稳 1200 ms（总静音；默认稳）</summary>
    public ECommitSilencePreset CommitSilencePreset { get; set; } = ECommitSilencePreset.Steady;

    /// <summary>
    /// VAD 静音边界之后客户端追加的静音（毫秒）= 总提交静音 − VAD 静音边界。
    /// VAD 发 SpeechEnded 前已等过 VadMinSilenceMs，这里只补差额，三档才真正生效：
    /// Fast=200 / Balanced=500 / Steady=800；不重复计入 VAD 边界。
    /// </summary>
    [JsonIgnore]
    public int CommitAfterSilenceMs => Math.Max(20, CommitSilenceMs - VadMinSilenceMs);

    /// <summary>Firered Stream-VAD 阈值（CLI 可传时生效）</summary>
    public float VadThreshold { get; set; } = 0.5f;

    /// <summary>平滑窗（毫秒）</summary>
    public int VadSmoothWindowMs { get; set; } = 50;

    /// <summary>起音确认最短语音（毫秒）</summary>
    public int VadMinSpeechMs { get; set; } = 150;

    /// <summary>VAD 静音边界（毫秒）</summary>
    public int VadMinSilenceMs { get; set; } = 400;

    /// <summary>最长话轮（毫秒；对齐 MostStar max_voice=30 s）</summary>
    public int VadMaxSpeechMs { get; set; } = 30_000;

    /// <summary>起音前保留的音频（毫秒；够盖住轻声起音晚的那一两秒）</summary>
    public int PreRollMs { get; set; } = 800;

    /// <summary>播完回听保护窗（毫秒）</summary>
    public int ResumeListeningDelayMs { get; set; } = 200;

    /// <summary>
    /// 等 transcript.text.done 的超时（毫秒）；只有 live 分支会用到（默认走整段识别）。
    /// 按实测模型定：qwen3-asr 196 ms、moss-transcribe-diarize 3078 ms，取后者留余量；手改 Live 时按自己模型调。
    /// </summary>
    public int FinalTimeoutMs { get; set; } = 3500;

    /// <summary>
    /// 静音看门狗（毫秒）：话轮中连续这么久的块电平低于 <see cref="VadWatchdogSilenceLevel"/> 就按静音到点判停，
    /// 不等 VAD 出 SpeechEnded（VAD 不出事件时不必等最长话轮硬超时）。
    /// </summary>
    public int VadWatchdogSilenceMs { get; set; } = 1500;

    /// <summary>静音看门狗的块电平阈值（float 采样 0..1 的 RMS）；要远低于轻说话电平（实测轻说 0.008–0.019）</summary>
    public float VadWatchdogSilenceLevel { get; set; } = 0.006f;

    /// <summary>流式 TTS 首包超时（毫秒）；超时回退句子级。0 表示不限制</summary>
    public int TtsFirstPacketTimeoutMs { get; set; } = 3000;

    /// <summary>流式 TTS 相邻包空闲超时（毫秒）；超时回退句子级。0 表示不限制</summary>
    public int TtsIdleTimeoutMs { get; set; } = 2000;

    /// <summary>
    /// 识别来源：默认整段（Segment）。audio.cpp 的 /v1/audio/transcriptions/live 要读完整个请求体才调识别，
    /// live 对现有模型没有流式收益，却每次都要先等 final 超时再整段重发一遍，所以默认只用整段。
    /// Live / Auto 仍然保留，手改可用于将来真有流式输出的模型。
    /// </summary>
    public ERealtimeAsrMode AsrMode { get; set; } = ERealtimeAsrMode.Segment;

    /// <summary>能否用流式 TTS；不支持或采样率未知时自动走句子级</summary>
    public bool TtsStreamingEnabled { get; set; } = true;

    /// <summary>VAD 来源：Auto 优先 CLI、失败降级能量；AudioCpp / Energy 强制</summary>
    public ERealtimeVadMode VadMode { get; set; } = ERealtimeVadMode.Auto;

    /// <summary>provider 范围：本地优先缺模型时允许远程整段回退；Local 只本地</summary>
    public ERealtimeProviderScope ProviderScope { get; set; } = ERealtimeProviderScope.LocalWithRemoteFallback;

    /// <summary>
    /// 服务端模型忙时的有限重试间隔（毫秒）；本地 audio.cpp 不会忙，M1 不消费、M2 多模型并发时启用。
    /// </summary>
    public int[] BusyRetryDelaysMs { get; set; } = [150, 300, 600];

    /// <summary>仅整段回退时可选的预览识别（只进字幕，不提交）；默认开，说话时就能看到字幕</summary>
    public bool PreviewTranscribeEnabled { get; set; } = true;

    /// <summary>长按后是否弹确认框（默认始终弹）</summary>
    public bool ConfirmOnStart { get; set; } = true;

    /// <summary>打断方式：仅按钮 / 戴耳机语音（M3；M1 恒为 ButtonOnly）</summary>
    public ERealtimeBargeInMode BargeInMode { get; set; } = ERealtimeBargeInMode.ButtonOnly;

    /// <summary>打断时机：立即取消代理轮（默认），或起音只暂停朗读、整句识别有效后才取消并提交</summary>
    public ERealtimeBargeInTiming BargeInTiming { get; set; } = ERealtimeBargeInTiming.Immediate;

    /// <summary>M3 语音打断的候选确认窗（毫秒）：给复核多一点音频，ASR 才不至于靠 0.3 s 的片段瞎猜</summary>
    public int BargeInConfirmMs { get; set; } = 500;

    /// <summary>M3 自声/回声的文本重叠阈值（0..1）</summary>
    public float BargeInOverlapThreshold { get; set; } = 0.6f;

    /// <summary>M3 不做文本复核的极速打断（默认关）</summary>
    public bool BargeInFastMode { get; set; }

    /// <summary>
    /// 话语组装总开关与等待上限（毫秒）：0 表示不做组装（静音到点即提交）；
    /// 大于 0 时具体等多久由 <see cref="TurnEndingPolicy"/> 决定，且不超过此值。
    /// </summary>
    public int UtteranceJoinGapMs { get; set; } = 3000;

    /// <summary>无终止标点且无强续说信号时的短确认窗（毫秒）；前置静音已等完，这里不再叠 3 秒</summary>
    public int TurnEndingShortConfirmMs { get; set; } = 700;

    /// <summary>有强续说信号（半句尾/续接词/末尾逗号顿号）时的等待（毫秒）</summary>
    public int TurnEndingContinuationWaitMs { get; set; } = 1600;

    /// <summary>语义判停模型判未完成、文本又无强信号时的扩展等待（毫秒）</summary>
    public int TurnEndingSemanticIncompleteWaitMs { get; set; } = 1500;

    /// <summary>语义判停是否启用（仅当检测到 audio.cpp smart_turn 模型时生效，否则退回文本规则）</summary>
    public bool SemanticTurnEnabled { get; set; } = true;

    /// <summary>语义判停判为说完的概率阈值（0..1）</summary>
    public double SemanticTurnThreshold { get; set; } = 0.6;

    /// <summary>提交后额外等待语义判停结果的上限（毫秒）；超时按 Unknown 走文本规则，不阻塞提交</summary>
    public int SemanticTurnGraceMs { get; set; } = 500;

    /// <summary>单次语义判停超时（毫秒，含 CLI 加载模型）；超时按 Unknown 处理</summary>
    public int SemanticTurnTimeoutMs { get; set; } = 2500;

    /// <summary>M3 播报首块音频入队后不判抢话的保护窗（毫秒）</summary>
    public int BargeInGuardMs { get; set; } = 150;

    /// <summary>M3 抢话候选段的最长收集时长（毫秒，含 pre-roll 之外的语音部分）</summary>
    public int BargeInCandidateMaxMs { get; set; } = 1200;

    /// <summary>M3 可选能量门限：候选段峰值块电平低于它就不送复核；0 表示关闭（默认）</summary>
    public float BargeInEnergyGateLevel { get; set; }

    /// <summary>实时语音回声消除（全双工设备 + WebRTC APM）：关掉或不可用时回退到分离的采集/播放路径</summary>
    public bool AecEnabled { get; set; } = true;

    /// <summary>回声消除的估计处理延迟（毫秒），用于对齐近端与远端信号</summary>
    public int AecLatencyMs { get; set; } = 40;

    /// <summary>
    /// 回声消除预热期（毫秒）：AEC 生效后累计播满这么多音频之前不做自动语音打断（留收敛时间）；
    /// 参考实现取 3 秒。耳机模式且 AEC 回退时不受此限。
    /// </summary>
    public int AecWarmupMs { get; set; } = 3000;

    /// <summary>实测 ERLE 低于它视为回声泄漏较多，自动打断改用更严格的回声阈值</summary>
    public double BargeInLeakErleDb { get; set; } = 20;

    /// <summary>自动打断复核文本的最小有效字数（不含标点，带插话指令词的短句除外）：挡 ASR 回声碎片</summary>
    public int BargeInMinChars { get; set; } = 4;

    /// <summary>
    /// 唤醒词快速通道（默认取当前角色名，可另配）：听到唤醒词直接打断、跳过文本过滤与回声探针；
    /// 不是必要条件，不喊也能直接说话打断
    /// </summary>
    public bool BargeInWakeWordEnabled { get; set; } = true;

    /// <summary>额外唤醒词（当前角色名始终算一个）</summary>
    public string[] BargeInWakeWords { get; set; } = [];

    /// <summary>
    /// 可选的声学回声探针（有 AEC 且播报中）：文本复核像是真抢话后临时静音播放，静音后采集仍有人声才真打断。
    /// 默认关：耳机档直接说话即可打断；外放想靠探针防自声时再开（会多一次约 200 ms 的短暂静音）
    /// </summary>
    public bool BargeInProbeEnabled { get; set; } = false;

    /// <summary>回声探针总时长（毫秒，含稳定期）：期间临时静音播放，采集端只听到真人声</summary>
    public int BargeInProbeMs { get; set; } = 200;

    /// <summary>回声探针开头忽略的稳定块数时长（毫秒）：等声卡/回声尾音落下</summary>
    public int BargeInProbeSettleMs { get; set; } = 60;

    /// <summary>回声探针判定「仍在说话」的块电平阈值（0..1 RMS）</summary>
    public float BargeInProbeLevel { get; set; } = 0.004f;

    /// <summary>当前档位对应的总提交静音（毫秒）</summary>
    [JsonIgnore]
    public int CommitSilenceMs => CommitSilencePreset switch
    {
        ECommitSilencePreset.Fast => 600,
        ECommitSilencePreset.Steady => 1200,
        _ => 900
    };
}

/// <summary>提交静音档位</summary>
public enum ECommitSilencePreset
{
    /// <summary>快：600 ms</summary>
    Fast,

    /// <summary>均衡：900 ms</summary>
    Balanced,

    /// <summary>稳：1200 ms</summary>
    Steady
}

/// <summary>识别来源</summary>
public enum ERealtimeAsrMode
{
    /// <summary>先 live，失败退整段</summary>
    Auto,

    /// <summary>只用 live</summary>
    Live,

    /// <summary>只用整段</summary>
    Segment
}

/// <summary>VAD 来源</summary>
public enum ERealtimeVadMode
{
    /// <summary>优先 audio.cpp CLI，失败降级能量</summary>
    Auto,

    /// <summary>只用 audio.cpp CLI</summary>
    AudioCpp,

    /// <summary>只用纯 C# 能量 VAD</summary>
    Energy
}

/// <summary>provider 范围</summary>
public enum ERealtimeProviderScope
{
    /// <summary>本地优先；本地缺模型/不支持时允许远程整段回退</summary>
    LocalWithRemoteFallback,

    /// <summary>只用本地 audio.cpp</summary>
    Local
}

/// <summary>打断方式（M3；M1 只用 ButtonOnly）</summary>
public enum ERealtimeBargeInMode
{
    /// <summary>只用按钮/ Esc / 状态条结束</summary>
    ButtonOnly,

    /// <summary>戴耳机时允许语音打断（需先确认无回声）</summary>
    VoiceWithHeadphones
}

/// <summary>语音打断时机</summary>
public enum ERealtimeBargeInTiming
{
    /// <summary>确认抢话即打断并取消代理轮（默认）</summary>
    Immediate,

    /// <summary>起音只暂停朗读，整句识别确认有效后才取消旧轮并提交；误触恢复播放</summary>
    AfterRecognition
}
