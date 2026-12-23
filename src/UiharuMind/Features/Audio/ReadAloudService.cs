using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 朗读进行到哪了
/// </summary>
public enum EReadAloudState
{
    Idle,

    /// <summary>在合成第一段（首次还要拉起引擎、加载模型）</summary>
    Preparing,

    Speaking
}

/// <summary>
/// 朗读：同一时刻只念一段文字，再点同一个来源就停。消息朗读与模型试听都走这里，新的一段会立刻停掉旧的
/// </summary>
public interface IReadAloudService
{
    /// <summary>
    /// 正在念的来源（如某条消息）；没在念为 null
    /// </summary>
    object? Owner { get; }

    /// <summary>
    /// 状态
    /// </summary>
    EReadAloudState State { get; }

    /// <summary>
    /// 来源或状态变了（在调用 <see cref="ToggleAsync"/> 的线程上触发）
    /// </summary>
    event Action? StateChanged;

    /// <summary>
    /// 念这段；它正在念就停。念完、被停或失败才返回，失败自己弹提示
    /// </summary>
    /// <param name="owner">来源，用来认「再点一次是停」</param>
    /// <param name="text">文字（可以是 Markdown）</param>
    /// <param name="style">怎么念（角色的声音、试听指定的模型与音色）；null 用默认</param>
    /// <param name="preview">是试听：就要听指定的那个，失败也不换本地</param>
    /// <returns>念到了结尾为 true；被停、被打断、失败、没字可念为 false</returns>
    Task<bool> ToggleAsync(object owner, string text, SpeechStyle? style = null, bool preview = false);

    /// <summary>
    /// 边来边念：段是陆续给的（如回复还在生成），念这段的同时取下一段去合成。它正在念就停
    /// </summary>
    /// <param name="owner">来源，用来认「再点一次是停」</param>
    /// <param name="chunks">已整理好、切好的段；等下一段时这边就静着，段给完了才算念完</param>
    /// <param name="style">怎么念；null 用默认</param>
    /// <returns>段给完且都念了为 true（一段都没有也算）；被停、被打断、失败为 false</returns>
    Task<bool> ToggleAsync(object owner, IAsyncEnumerable<string> chunks, SpeechStyle? style = null);

    /// <summary>
    /// 放一个音频文件（如智能体配好的音）；它正在放就停。与朗读同一路，互相打断
    /// </summary>
    /// <param name="owner">来源（如工具卡），用来认「再点一次是停」</param>
    /// <param name="path">wav / mp3 文件</param>
    /// <returns>放到了结尾为 true；被停、被打断、失败为 false</returns>
    Task<bool> PlayFileAsync(object owner, string path);

    /// <summary>
    /// 停
    /// </summary>
    void Stop();
}

/// <summary>
/// 朗读的实现：整理文字 → 切句 → 合成下一句的同时播这一句。语种交给 provider 挑会说的模型
/// </summary>
public sealed class ReadAloudService : IReadAloudService
{
    private readonly Func<string?, IAudioProvider> _tts;
    private readonly IAudioPlayer _player;
    private readonly IMessageService _messages;
    private readonly Func<IAudioProvider, string?, IAudioProvider?>? _fallback;
    private readonly Func<float>? _speed;
    private readonly Func<bool>? _blocked; //实时语音占用时拒绝朗读/试听
    private readonly IStreamingAudioPlayer? _streaming; //常驻流式输出；null 退回一次性播放器
    private readonly RealtimeVoiceSettingConfig _streamingSettings; //流式开关与超时口径（与实时语音同一份）
    private CancellationTokenSource? _session;
    private volatile IAudioOutput? _liveOutput; //正在流式播放的输出（Stop 时立刻静音）

    /// <param name="tts">合成用的 provider：指定的 id → provider，null 为默认（每次念时现取，免得启动就碰语音引擎）</param>
    /// <param name="player">播放（本地文件、以及没有常驻流式输出时的退路）</param>
    /// <param name="messages">失败提示</param>
    /// <param name="fallback">默认的在线服务失败时换哪个（失败的、文字语种 → 备用，没有为 null）；null 不换</param>
    /// <param name="speed">语速倍率（每次念时现取）；null 为原速</param>
    /// <param name="blocked">实时语音占用时拒绝朗读/试听；null 不限制</param>
    /// <param name="streaming">常驻流式输出；null 每句交给一次性播放器</param>
    /// <param name="streamingSettings">流式开关与超时口径；null 用默认（流式开）</param>
    public ReadAloudService(Func<string?, IAudioProvider> tts, IAudioPlayer player, IMessageService messages,
        Func<IAudioProvider, string?, IAudioProvider?>? fallback = null, Func<float>? speed = null,
        Func<bool>? blocked = null, IStreamingAudioPlayer? streaming = null,
        RealtimeVoiceSettingConfig? streamingSettings = null)
    {
        _tts = tts;
        _player = player;
        _messages = messages;
        _fallback = fallback;
        _speed = speed;
        _blocked = blocked;
        _streaming = streaming;
        _streamingSettings = streamingSettings ?? new RealtimeVoiceSettingConfig();
    }

    public object? Owner { get; private set; }

    public EReadAloudState State { get; private set; }

    public event Action? StateChanged;

    public async Task<bool> ToggleAsync(object owner, string text, SpeechStyle? style = null, bool preview = false)
    {
        if (ReferenceEquals(owner, Owner))
        {
            Stop();
            return false;
        }

        Stop();
        string clean = SpeechText.Clean(text);
        IReadOnlyList<string> chunks = SpeechText.Split(clean);
        if (chunks.Count == 0)
        {
            _messages.ShowNotification(Loc.Text(LangKey.ReadAloudNothing));
            return false;
        }

        return await SpeakAsync(owner, Listed(chunks), SpeechText.DetectLanguage(clean), style, preview);
    }

    public Task<bool> ToggleAsync(object owner, IAsyncEnumerable<string> chunks, SpeechStyle? style = null)
    {
        if (ReferenceEquals(owner, Owner))
        {
            Stop();
            return Task.FromResult(false);
        }

        Stop();
        return SpeakAsync(owner, chunks, null, style, false);
    }

    // 逐句合成：合成出口共用构造（流式优先、不支持或失败回退整段），块到即交给出声目标；
    // 语种没给就按第一段判，之后整路不变（免得半路换模型、换声音）
    private async Task<bool> SpeakAsync(object owner, IAsyncEnumerable<string> chunks, string? language,
        SpeechStyle? style, bool preview)
    {
        if (_blocked?.Invoke() == true) return false;
        CancellationTokenSource session = Begin(owner, EReadAloudState.Preparing);
        IAsyncEnumerator<string> source = chunks.GetAsyncEnumerator(session.Token);
        IReadAloudSink? sink = null;
        StreamingReadAloudSink? live = null;
        bool finished = false;
        try
        {
            IAudioProvider tts = preview ? _tts(style?.Provider) : WithFallback(_tts(style?.Provider));
            SpeechChunkStreamer streamer = new(new SpeechChunkOptions
            {
                StreamingEnabled = () => _streamingSettings.TtsStreamingEnabled,
                StreamingOf = provider => provider as IStreamingAudioSynthesizer,
                FirstPacketTimeoutMs = () => _streamingSettings.TtsFirstPacketTimeoutMs,
                IdleTimeoutMs = () => _streamingSettings.TtsIdleTimeoutMs
            });
            if (_streaming != null)
            {
                live = await StreamingReadAloudSink.OpenAsync(_streaming, session.Token).ConfigureAwait(false);
                _liveOutput = live.Output;
                sink = live;
            }
            else
            {
                sink = new PlayerReadAloudSink(_player); // 没接常驻输出：每句拼成 WAV 交给一次性播放器
            }

            // 这一句的第一块到了就切 Speaking
            async IAsyncEnumerable<AudioChunk> SpeakingAsync(IAsyncEnumerable<AudioChunk> inner,
                [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                bool speaking = false;
                await foreach (AudioChunk chunk in inner.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    if (!speaking)
                    {
                        speaking = true;
                        SetState(owner, EReadAloudState.Speaking);
                    }
                    yield return chunk;
                }
            }

            AudioSynthesisRequest? request = null;
            bool interrupted = false;
            while (await source.MoveNextAsync().ConfigureAwait(false))
            {
                request ??= new AudioSynthesisRequest("", style?.Voice, Speed(style?.Speed), style?.Model,
                    language ?? SpeechText.DetectLanguage(source.Current), style?.Instruction);
                IAsyncEnumerable<AudioChunk> audio = SpeakingAsync(
                    streamer.SynthesizeAsync(tts, request with { Text = source.Current }, true, session.Token),
                    session.Token);
                // 被别处的播放（如试听）打断也算停
                if (!await sink.PlayAsync(audio, session.Token).ConfigureAwait(false))
                {
                    interrupted = true;
                    break;
                }
            }

            if (!interrupted)
            {
                await sink.WaitFinishedAsync(session.Token).ConfigureAwait(false);
                finished = true;
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
        }
        catch (Exception e) when (AudioErrorText.IsExpected(e))
        {
            Log.Warning($"Read aloud failed: {e.Message}");
            if (_session == session)
                _messages.ShowNotification(Loc.Text(LangKey.ReadAloudFailed, AudioErrorText.Describe(e)),
                    severity: MessageSeverity.Warning);
        }
        finally
        {
            if (live != null && ReferenceEquals(_liveOutput, live.Output)) _liveOutput = null;
            if (!finished) session.Cancel(); //半路停下：还在等字、在合成的一句一并放弃
            try
            {
                if (sink != null) await sink.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warning($"Read aloud release failed: {e.Message}");
            }
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 半路停下时来源可能已经不干净，收尾不再往上抛
            }
            End(session);
        }

        return finished;
    }

    private static async IAsyncEnumerable<string> Listed(IReadOnlyList<string> chunks)
    {
        foreach (string chunk in chunks) yield return chunk;
        await Task.CompletedTask;
    }

    public async Task<bool> PlayFileAsync(object owner, string path)
    {
        if (ReferenceEquals(owner, Owner))
        {
            Stop();
            return false;
        }

        Stop();
        EAudioFormat? format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => EAudioFormat.Wav,
            ".mp3" => EAudioFormat.Mp3,
            _ => null
        };
        CancellationTokenSource session = Begin(owner, EReadAloudState.Speaking);
        try
        {
            if (format == null) throw new NotSupportedException($"Cannot play '{Path.GetFileName(path)}'.");
            byte[] bytes = await File.ReadAllBytesAsync(path, session.Token);
            await using MemoryStream stream = new(bytes, false);
            return await _player.PlayAsync(new AudioSynthesisResult(stream, format.Value), session.Token);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or AudioDeviceException
                                      or NotSupportedException)
        {
            Log.Warning($"Play audio file failed: {e.Message}");
            if (_session == session)
                _messages.ShowNotification(Loc.Text(LangKey.ReadAloudFailed, AudioErrorText.Describe(e)),
                    severity: MessageSeverity.Warning);
            return false;
        }
        finally
        {
            End(session);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? session = _session;
        if (session == null) return;
        _session = null;
        IAudioOutput? liveOutput = _liveOutput;
        _liveOutput = null;
        try
        {
            liveOutput?.Clear(); // 先静音再取消：朗读循环醒来会立刻释放输出
        }
        catch (ObjectDisposedException)
        {
            // 输出刚被朗读循环那头释放了
        }
        session.Cancel();
        SetState(null, EReadAloudState.Idle);
    }

    // 指定了（角色自己的语速）用指定的，否则跟全局
    private CancellationTokenSource Begin(object owner, EReadAloudState state)
    {
        CancellationTokenSource session = new();
        _session = session;
        SetState(owner, state);
        return session;
    }

    // 还是这一路就回到空闲（被新的一路顶掉的不动状态）
    private void End(CancellationTokenSource session)
    {
        if (_session == session)
        {
            _session = null;
            SetState(null, EReadAloudState.Idle);
        }

        session.Dispose();
    }

    private float? Speed(float? own)
    {
        float speed = Math.Clamp(own ?? _speed?.Invoke() ?? 1f, AudioSettingConfig.MinSpeed, AudioSettingConfig.MaxSpeed);
        return speed == 1f ? null : speed;
    }

    // 在线服务念（不是试听）：连不上时这一段剩下的改用本地模型，提示一句
    private IAudioProvider WithFallback(IAudioProvider tts)
    {
        if (_fallback == null || tts.IsLocal) return tts;
        return new FallbackAudioProvider(tts, language => _fallback(tts, language), (failed, e) =>
        {
            Log.Warning($"Read aloud fell back to local: {e.Message}");
            _messages.ShowNotification(Loc.Text(LangKey.ReadAloudFellBack, failed.DisplayName, AudioErrorText.Describe(e)),
                severity: MessageSeverity.Warning);
        });
    }

    private void SetState(object? owner, EReadAloudState state)
    {
        if (ReferenceEquals(owner, Owner) && state == State) return;
        Owner = owner;
        State = state;
        StateChanged?.Invoke();
    }
}
