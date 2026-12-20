namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 流式文本 → 可念句段的游标：跟踪已消费的原文位置，只在完整句末交出文字，收尾时交出剩余。
/// 从 <c>LiveSpeechSource</c> 抽出，朗读与实时读句共用，不复制分句逻辑；无 UI/时钟依赖。
/// </summary>
public sealed class SpeechChunkCursor
{
    private int _consumed;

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
        result.AddRange(SpeechText.Split(SpeechText.Clean(piece)));
        return result;
    }

    /// <summary>重置游标（换一条气泡/新话轮时）</summary>
    public void Reset() => _consumed = 0;
}
