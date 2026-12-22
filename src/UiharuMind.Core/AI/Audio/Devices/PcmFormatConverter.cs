namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 单声道 float（任意采样率）→ 48 kHz 双声道交错 float，与播放设备格式一致。
/// 纯函数、线性插值、可单测；不做变速。
/// </summary>
public static class PcmFormatConverter
{
    /// <summary>目标采样率（与 SoundFlowAudioPlayer.DeviceFormat 一致）</summary>
    public const int DeviceSampleRate = 48000;

    /// <summary>转换到设备格式</summary>
    /// <param name="mono">单声道 float 采样</param>
    /// <param name="sourceRate">源采样率</param>
    /// <returns>48 kHz 双声道交错 float（左、右、左、右…）</returns>
    public static float[] ToDevice(ReadOnlySpan<float> mono, int sourceRate)
    {
        if (mono.IsEmpty) return [];
        int outFrames = sourceRate == DeviceSampleRate
            ? mono.Length
            : (int)Math.Round((double)mono.Length * DeviceSampleRate / sourceRate);
        float[] result = new float[outFrames * 2];
        for (int i = 0; i < outFrames; i++)
        {
            float sample = sourceRate == DeviceSampleRate ? mono[i] : SampleAt(mono, sourceRate, DeviceSampleRate, i);
            result[i * 2] = sample;
            result[i * 2 + 1] = sample;
        }
        return result;
    }

    /// <summary>单声道 float（任意采样率）→ 目标采样率单声道 float，线性插值；不做变速</summary>
    /// <param name="mono">单声道 float 采样</param>
    /// <param name="sourceRate">源采样率</param>
    /// <param name="targetRate">目标采样率</param>
    /// <returns>目标采样率的单声道 float 采样</returns>
    public static float[] ToMono(ReadOnlySpan<float> mono, int sourceRate, int targetRate)
    {
        if (mono.IsEmpty) return [];
        if (sourceRate == targetRate) return mono.ToArray();
        int outFrames = (int)Math.Round((double)mono.Length * targetRate / sourceRate);
        float[] result = new float[outFrames];
        for (int i = 0; i < outFrames; i++)
            result[i] = SampleAt(mono, sourceRate, targetRate, i);
        return result;
    }

    /// <summary>
    /// 单声道整数倍降采样：每 <paramref name="factor"/> 个源采样取均值（兼顾抗混叠），不分配内存。
    /// 末尾不足一组的样本丢弃——流式调用方自行保留残留并在下一块拼上。
    /// </summary>
    /// <param name="source">源采样</param>
    /// <param name="factor">降采样倍数（源采样率 / 目标采样率）</param>
    /// <param name="destination">输出缓冲，至少 source.Length / factor 个采样</param>
    /// <returns>写入的输出采样数</returns>
    public static int DownsampleMono(ReadOnlySpan<float> source, int factor, Span<float> destination)
    {
        if (factor < 1) throw new ArgumentOutOfRangeException(nameof(factor));
        int outCount = source.Length / factor;
        for (int i = 0; i < outCount; i++)
        {
            float sum = 0f;
            int start = i * factor;
            for (int j = 0; j < factor; j++) sum += source[start + j];
            destination[i] = sum / factor;
        }
        return outCount;
    }

    private static float SampleAt(ReadOnlySpan<float> mono, int sourceRate, int targetRate, int outFrame)
    {
        double pos = (double)outFrame * sourceRate / targetRate;
        int i0 = (int)pos;
        if (i0 >= mono.Length - 1) return mono[^1];
        float frac = (float)(pos - i0);
        return mono[i0] * (1 - frac) + mono[i0 + 1] * frac;
    }
}
