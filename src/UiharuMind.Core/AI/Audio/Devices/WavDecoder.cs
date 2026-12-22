using System.Buffers.Binary;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 读 16-bit PCM WAV 成单声道 float：整段回退的 TTS 结果入队播放时用。
/// 与 <see cref="WavEncoder"/> 对称；多声道取平均，认不出返回 false。
/// </summary>
public static class WavDecoder
{
    /// <summary>只读 WAV 头里的采样率与声道数，不解码样本（探测流式 TTS 输出格式时用）</summary>
    /// <param name="wav">WAV 字节</param>
    /// <param name="sampleRate">采样率</param>
    /// <param name="channels">声道数</param>
    /// <returns>是否认出为 PCM16 WAV</returns>
    public static bool TryReadFormat(ReadOnlySpan<byte> wav, out int sampleRate, out int channels) =>
        TryReadFmt(wav, out sampleRate, out channels, out _);

    /// <summary>把 PCM16 WAV 解码为单声道 float（-1..1）</summary>
    /// <param name="wav">WAV 字节</param>
    /// <param name="samples">解码出的单声道采样</param>
    /// <param name="sampleRate">采样率</param>
    /// <returns>是否识别为支持的 WAV</returns>
    public static bool TryDecodeToFloat(ReadOnlySpan<byte> wav, out float[] samples, out int sampleRate)
    {
        samples = [];
        sampleRate = 0;
        if (!TryReadFmt(wav, out int fmtRate, out int channels, out ReadOnlySpan<byte> data) || data.IsEmpty)
            return false;
        sampleRate = fmtRate;
        int bytesPerFrame = channels * 2;
        int frames = data.Length / bytesPerFrame;
        samples = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
                sum += BinaryPrimitives.ReadInt16LittleEndian(data.Slice(i * bytesPerFrame + c * 2, 2));
            samples[i] = sum / channels / short.MaxValue;
        }
        return true;
    }

    // 扫描 RIFF 块：认 PCM16 的 fmt 与 data
    private static bool TryReadFmt(ReadOnlySpan<byte> wav, out int sampleRate, out int channels,
        out ReadOnlySpan<byte> data)
    {
        sampleRate = 0;
        channels = 0;
        data = [];
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
            return false;

        int bits = 0;
        for (int offset = 12; offset + 8 <= wav.Length;)
        {
            ReadOnlySpan<byte> id = wav.Slice(offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(wav[(offset + 4)..]);
            if (size < 0) return false;
            int body = offset + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (body + 16 > wav.Length) return false;
                if (BinaryPrimitives.ReadInt16LittleEndian(wav[body..]) != 1) return false; // 只认 PCM
                channels = BinaryPrimitives.ReadInt16LittleEndian(wav[(body + 2)..]);
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav[(body + 4)..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(wav[(body + 14)..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                // size>0 严格按块边界取，不吞掉后续 chunk；只有流式写 0 才兜底取到末尾
                int length = size > 0 ? Math.Min(size, wav.Length - body) : wav.Length - body;
                data = wav.Slice(body, Math.Max(0, length));
            }
            offset = body + size + (size & 1);
        }
        return channels > 0 && bits == 16 && sampleRate > 0;
    }
}
