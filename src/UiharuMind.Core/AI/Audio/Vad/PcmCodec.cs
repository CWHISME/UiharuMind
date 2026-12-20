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
