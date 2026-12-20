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
            float sample = sourceRate == DeviceSampleRate ? mono[i] : SampleAt(mono, sourceRate, i);
            result[i * 2] = sample;
            result[i * 2 + 1] = sample;
        }
        return result;
    }

    private static float SampleAt(ReadOnlySpan<float> mono, int sourceRate, int outFrame)
    {
        double pos = (double)outFrame * sourceRate / DeviceSampleRate;
        int i0 = (int)pos;
        if (i0 >= mono.Length - 1) return mono[^1];
        float frac = (float)(pos - i0);
        return mono[i0] * (1 - frac) + mono[i0 + 1] * frac;
    }
}
