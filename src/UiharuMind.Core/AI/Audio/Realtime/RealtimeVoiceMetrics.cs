using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>一轮实时语音的分项计时（毫秒）；-1 表示未发生</summary>
public sealed class RealtimeTurnMetrics
{
    /// <summary>话轮代际</summary>
    public int Generation { get; init; }

    /// <summary>VAD 静音边界到提交（毫秒）</summary>
    public long CommitWaitMs { get; set; } = -1;

    /// <summary>关请求到 final（毫秒）</summary>
    public long AsrFinalMs { get; set; } = -1;

    /// <summary>整段回退识别耗时（毫秒）</summary>
    public long AsrFallbackMs { get; set; } = -1;

    /// <summary>提交到首块音频入队（毫秒）</summary>
    public long TtftMs { get; set; } = -1;

    /// <summary>首块 TTS 到达（毫秒）</summary>
    public long TtsFirstPacketMs { get; set; } = -1;

    /// <summary>抢话确认耗时（毫秒）</summary>
    public long BargeInDetectMs { get; set; } = -1;

    /// <summary>抢话到静音（毫秒）</summary>
    public long BargeInToSilenceMs { get; set; } = -1;

    /// <summary>过早提交（confirmed 为是否复核确认）</summary>
    public bool PrematureCommit { get; set; }
}

/// <summary>实时语音指标收集：当前轮分项 + 累计计数，收尾打一条结构化日志</summary>
public sealed class RealtimeVoiceMetrics
{
    private readonly object _gate = new();
    private RealtimeTurnMetrics _current = new();
    private bool _logged; // 本轮是否已打过日志：多个收尾路径都调 LogTurn，只让第一行生效

    /// <summary>开始新一轮</summary>
    public void BeginTurn(int generation)
    {
        lock (_gate)
        {
            _current = new RealtimeTurnMetrics { Generation = generation };
            _logged = false;
        }
    }

    /// <summary>当前轮指标快照（测试与排障用）</summary>
    internal RealtimeTurnMetrics Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>本轮是否已打过日志（测试用：验证多收尾路径只打一次）</summary>
    internal bool IsLogged
    {
        get { lock (_gate) return _logged; }
    }

    /// <summary>记分项（毫秒）</summary>
    public void Note(Action<RealtimeTurnMetrics> set)
    {
        lock (_gate) set(_current);
    }

    /// <summary>收尾：打一条结构化日志；同一轮只打一次（多个收尾路径都调它）</summary>
    public void LogTurn()
    {
        RealtimeTurnMetrics m;
        lock (_gate)
        {
            if (_logged) return;
            _logged = true;
            m = _current;
        }
        Log.Debug($"realtime_turn gen={m.Generation} commit_wait_ms={m.CommitWaitMs} asr_final_ms={m.AsrFinalMs} " +
                 $"asr_fallback_ms={m.AsrFallbackMs} ttft_ms={m.TtftMs} tts_first_packet_ms={m.TtsFirstPacketMs} " +
                 $"bargein_detect_ms={m.BargeInDetectMs} bargein_to_silence_ms={m.BargeInToSilenceMs} " +
                 $"premature_commit={m.PrematureCommit}");
    }
}
