namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 流式文本 → 可念句段的游标：跟踪已消费的原文位置，只在完整句末交出文字，收尾时交出剩余。
/// 从 <c>LiveSpeechSource</c> 抽出，朗读与实时读句共用，不复制分句逻辑；无 UI/时钟依赖。
/// </summary>
public sealed class SpeechChunkCursor
{
    private readonly int _firstChunkLength; //只有第一段用它：实时读句取更短的值，第一句先出声更快

    private int _consumed;
    private bool _emitted; //是否已交出过第一段

    /// <summary>
    /// </summary>
    /// <param name="firstChunkLength">第一段上限，默认 <see cref="SpeechText.FirstChunkLength"/>；后续段照常按该默认值</param>
    public SpeechChunkCursor(int firstChunkLength = SpeechText.FirstChunkLength)
    {
        _firstChunkLength = firstChunkLength;
    }

    /// <summary>已消费的原文长度</summary>
    public int Consumed => _consumed;

    /// <summary>
    /// 喂入"到目前为止的全文"与是否已完成，返回本次新交出的可念句段。
    /// </summary>
    /// <param name="text">到目前为止的全文（原样，通常含 Markdown）</param>
    /// <param name="isDone">全文是否已结束</param>
    /// <returns>新切出的段（已整理）；没有完整句时为 0 条</returns>
    public IReadOnlyList<string> Read(string text, bool isDone)
    {
        List<string> result = [];
        if (text.Length < _consumed) _consumed = text.Length;
        int ready = isDone ? text.Length : SpeechText.CompleteLength(text, _consumed);
        if (ready <= _consumed)
        {
            if (isDone) _consumed = text.Length;
            return result;
        }

        string piece = text[_consumed..ready];
        _consumed = ready;
        // 只有整条回复的第一段用短上限；往后的段按朗读路径的默认值，别把每句都切碎
        result.AddRange(SpeechText.Split(SpeechText.Clean(piece),
            _emitted ? SpeechText.FirstChunkLength : _firstChunkLength));
        if (result.Count > 0) _emitted = true;
        return result;
    }

    /// <summary>重置游标（换一条气泡/新话轮时）</summary>
    public void Reset()
    {
        _consumed = 0;
        _emitted = false;
    }
}
