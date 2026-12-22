using System.Buffers.Binary;

namespace UiharuMind.Core.AI.Audio;

/// <summary>PCM float 与 PCM16LE 的互转、帧能量等纯函数（16 kHz 单声道 scalars）</summary>
public static class PcmCodec
{
    /// <summary>float [-1,1] 转 PCM16LE 小端</summary>
    public static void FloatToPcm16Le(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        int count = Math.Min(samples.Length, destination.Length / 2);
        for (int i = 0; i < count; i++)
        {
            int value = (int)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), (short)value);
        }
    }

    /// <summary>PCM16LE 小端转 float [-1,1]</summary>
    public static void Pcm16LeToFloat(ReadOnlySpan<byte> pcm16Le, Span<float> destination)
    {
        int count = Math.Min(pcm16Le.Length / 2, destination.Length);
        for (int i = 0; i < count; i++)
        {
            short value = BinaryPrimitives.ReadInt16LittleEndian(pcm16Le.Slice(i * 2, 2));
            destination[i] = value / (float)short.MaxValue;
        }
    }

    /// <summary>交错 PCM16LE 转单声道 float；双声道按左右均值，不完整尾帧留给调用方拼接</summary>
    /// <param name="pcm16Le">原始字节</param>
    /// <param name="destination">单声道采样输出</param>
    /// <param name="channels">声道数（1 或 2）</param>
    /// <returns>写入的采样数</returns>
    public static int Pcm16LeToMono(ReadOnlySpan<byte> pcm16Le, Span<float> destination, int channels)
    {
        if (channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        int frames = pcm16Le.Length / (2 * channels);
        int count = Math.Min(frames, destination.Length);
        for (int i = 0; i < count; i++)
        {
            int offset = i * 2 * channels;
            float sum = 0;
            for (int c = 0; c < channels; c++)
                sum += BinaryPrimitives.ReadInt16LittleEndian(pcm16Le.Slice(offset + c * 2, 2));
            destination[i] = sum / (channels * (float)short.MaxValue);
        }

        return count;
    }

    /// <summary>float 采样换算成 float 量纲的 RMS（0..1）</summary>
    public static float Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0f;
        double sum = 0;
        foreach (float s in samples) sum += (double)s * s;
        return (float)Math.Sqrt(sum / samples.Length);
    }

    /// <summary>PCM16 量纲的 RMS（0..32767），能量 VAD 用</summary>
    public static float RmsPcm16(ReadOnlySpan<byte> pcm16Le)
    {
        int frames = pcm16Le.Length / 2;
        if (frames == 0) return 0f;
        double sum = 0;
        for (int i = 0; i < frames; i++)
        {
            short value = BinaryPrimitives.ReadInt16LittleEndian(pcm16Le.Slice(i * 2, 2));
            sum += (double)value * value;
        }
        return (float)Math.Sqrt(sum / frames);
    }
}
