namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 保留最近 pre-roll 音频 + 当前话轮 PCM16 的环形缓冲。纯逻辑、无时钟：判停计时在会话侧按块推进。
/// </summary>
public sealed class PcmTurnBuffer
{
    private const int BytesPerSample = 2;
    private readonly int _sampleRate;
    private readonly int _preRollBytes;
    private readonly int _maxBytes;
    private readonly Queue<byte> _preRoll = new();
    private readonly List<byte> _turn = new();
    private bool _inTurn;

    /// <summary></summary>
    /// <param name="sampleRate">采样率，默认 16000</param>
    /// <param name="preRollMs">保留的起音前音频毫秒数</param>
    /// <param name="maxUtteranceMs">单话轮最长毫秒数，超过截断并置 IsFull</param>
    public PcmTurnBuffer(int sampleRate = 16000, int preRollMs = 300, int maxUtteranceMs = 20_000)
    {
        _sampleRate = sampleRate;
        _preRollBytes = sampleRate * preRollMs / 1000 * BytesPerSample;
        _maxBytes = sampleRate * maxUtteranceMs / 1000 * BytesPerSample;
    }

    /// <summary>当前话轮是否已到最长上限</summary>
    public bool IsFull { get; private set; }

    /// <summary>当前话轮 PCM16（含 pre-roll）</summary>
    public ReadOnlyMemory<byte> CurrentTurnPcm => _turn.Count == 0 ? ReadOnlyMemory<byte>.Empty : _turn.ToArray();

    /// <summary>当前话轮时长（毫秒，含 pre-roll）</summary>
    public int CurrentTurnMs => _turn.Count / BytesPerSample * 1000 / _sampleRate;

    /// <summary>喂一块 PCM16LE：空闲时只滚动 pre-roll，话轮中同时累积当前段</summary>
    public void Append(ReadOnlySpan<byte> pcm16Le)
    {
        foreach (byte b in pcm16Le) _preRoll.Enqueue(b);
        while (_preRoll.Count > _preRollBytes) _preRoll.Dequeue();

        if (!_inTurn || IsFull) return;
        foreach (byte b in pcm16Le) _turn.Add(b);
        if (_turn.Count >= _maxBytes)
        {
            IsFull = true;
            if (_turn.Count > _maxBytes) _turn.RemoveRange(_maxBytes, _turn.Count - _maxBytes);
        }
    }

    /// <summary>开始一个新话轮：以 pre-roll 作为开头</summary>
    public void BeginTurn()
    {
        _turn.Clear();
        _turn.AddRange(_preRoll);
        _inTurn = true;
        IsFull = false;
    }

    /// <summary>结束当前话轮（停止累积；内容保留到下次 BeginTurn/Reset）</summary>
    public void EndTurn() => _inTurn = false;

    /// <summary>恢复当前话轮累积（保留已有内容，用于按钮候选 VAD 重新起音续接）</summary>
    public void ResumeTurn()
    {
        _inTurn = true;
        IsFull = false;
    }

    /// <summary>清空并可选写入抢话候选段，作为下一话轮开头</summary>
    public void Reset(ReadOnlySpan<byte> seedPcm16Le = default)
    {
        _turn.Clear();
        _inTurn = false;
        IsFull = false;
        if (seedPcm16Le.IsEmpty) return;
        _turn.AddRange(seedPcm16Le.ToArray());
        _inTurn = true;
    }

    /// <summary>取某采样区间（16 kHz 采样下标）的 PCM16；越界部分截断</summary>
    public ReadOnlyMemory<byte> Slice(long startSample, long endSample)
    {
        int start = (int)Math.Max(0, startSample) * BytesPerSample;
        int end = (int)Math.Max(0, endSample) * BytesPerSample;
        if (start >= end || start >= _turn.Count) return ReadOnlyMemory<byte>.Empty;
        end = Math.Min(end, _turn.Count);
        return _turn.GetRange(start, end - start).ToArray();
    }
}
