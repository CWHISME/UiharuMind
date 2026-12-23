using UiharuMind.Core.Configs;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 音频设置：TTS / ASR 各自默认用哪个 provider、默认音色。provider 的 Id 落盘；
/// 未注册时调用方落到第一个能跑的（与本地引擎的 LocalEngineId 同语义）。
/// 远程音频服务的凭据与条目不在这里——那是单独登记的模型配置（照生图模型先例，见 ADR 0052）。
/// </summary>
public class AudioSettingConfig : TConfigBase<AudioSettingConfig>
{
    /// <summary>
    /// 语速允许的范围
    /// </summary>
    public const float MinSpeed = 0.5f;

    /// <inheritdoc cref="MinSpeed"/>
    public const float MaxSpeed = 2f;

    /// <summary>合成默认用哪个 provider；空 = 第一个会合成的</summary>
    public string? PreferredTtsProviderId { get; set; }

    /// <summary>听写默认用哪个 provider；空 = 第一个会听写的</summary>
    public string? PreferredAsrProviderId { get; set; }

    /// <summary>朗读语速倍率（试听也用它）</summary>
    public float ReadAloudSpeed { get; set; } = 1f;

    /// <summary>默认的在线服务连不上、超时时，这一次改用本地模型（默认关：会等本地加载、换声音、占内存）</summary>
    public bool FallbackToLocal { get; set; }

    /// <summary>
    /// 解析生效语速：角色自己的优先，没设跟全局（<see cref="SpeechStyle.Speed"/> 的契约）；原速返回 null（不要求变速）
    /// </summary>
    /// <param name="styleSpeed">角色声音里的语速倍率；null 跟全局</param>
    /// <param name="globalSpeed">全局语速倍率</param>
    /// <returns>生效语速；原速为 null</returns>
    public static float? ResolveSpeed(float? styleSpeed, float globalSpeed)
    {
        float speed = Math.Clamp(styleSpeed ?? globalSpeed, MinSpeed, MaxSpeed);
        return speed == 1f ? null : speed;
    }
}
