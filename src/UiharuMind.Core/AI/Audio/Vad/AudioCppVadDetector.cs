using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading.Channels;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// audio.cpp CLI VAD 实现：常驻 <c>audiocpp_cli --task vad --mode streaming --audio -</c> 子进程，
/// stdin 写 PCM、stdout 解析成 VadEvent。CLI 或 firered VAD 模型缺失时 <see cref="IsAvailable"/> 为 false，
/// 由组合方退回 <see cref="EnergyVadDetector"/>。stdout 事件格式随 CLI 版本而定，解析器做容错。
/// </summary>
public sealed class AudioCppVadDetector : IVadDetector
{
    private readonly string _cliPath;
    private readonly string _modelPath;

    private AudioCppVadDetector(string cliPath, string modelPath)
    {
        _cliPath = cliPath;
        _modelPath = modelPath;
    }

    /// <summary>CLI 与模型都存在才可用</summary>
    public bool IsAvailable => File.Exists(_cliPath) && File.Exists(_modelPath);

    /// <summary>
    /// 尝试从引擎定位 CLI 与 firered VAD 模型；缺一返回 null（调用方退回能量 VAD）。
    /// </summary>
    public static AudioCppVadDetector? TryCreate(AudioCppEngine engine)
    {
        string? cli = AudioCppCliLocator.LocateCli(engine);
        string? model = AudioCppCliLocator.LocateVadModel(engine);
        if (cli == null || model == null || !File.Exists(cli) || !File.Exists(model)) return null;
        return new AudioCppVadDetector(cli, model);
    }

    /// <summary>开一个 CLI VAD 会话</summary>
    public Task<IVadSession> OpenAsync(VadOptions options, CancellationToken cancellationToken) =>
        Task.FromResult<IVadSession>(new AudioCppVadSession(_cliPath, _modelPath, options));
}

/// <summary>CLI VAD 会话：writer 写 stdin、reader 解析 stdout；异常退出由会话层决定重启/降级</summary>
internal sealed class AudioCppVadSession : IVadSession
{
    private const int MaxQueuedFrames = 64; // 有界输入队列：64 帧 ≈ 1.28 s @20 ms，满了丢帧并计数
    private static readonly TimeSpan ExitGrace = TimeSpan.FromMilliseconds(300);

    private readonly Process _process;
    private readonly Channel<byte[]> _stdin = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(MaxQueuedFrames) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<VadEvent> _events = Channel.CreateUnbounded<VadEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private readonly Task _reader;
    private readonly Task _stderrDrain;
    private long _overflowFrames;
    private bool _disposed;

    /// <summary>启动 CLI 子进程并启动读写任务</summary>
    public AudioCppVadSession(string cliPath, string modelPath, VadOptions options)
    {
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = cliPath,
                Arguments = BuildArguments(modelPath, options),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        _process.Start();
        _writer = Task.Run(WriteLoopAsync);
        _reader = Task.Run(ReadLoopAsync);
        _stderrDrain = Task.Run(DrainStderrAsync);
    }

    /// <summary>输入积压被丢的帧数（会话层据此记 vad_overflow 降级）</summary>
    public long OverflowFrames => Interlocked.Read(ref _overflowFrames);

    /// <summary>事件流</summary>
    public IAsyncEnumerable<VadEvent> Events => _events.Reader.ReadAllAsync();

    /// <summary>把 PCM 帧写入有界输入通道；队列满则丢帧计数（不逐字节写，避免每秒 3.2 万次写入）</summary>
    public ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        if (_disposed || pcm16Le.IsEmpty) return ValueTask.CompletedTask;
        if (!_stdin.Writer.TryWrite(pcm16Le.ToArray()))
            Interlocked.Increment(ref _overflowFrames);
        return ValueTask.CompletedTask;
    }

    /// <summary>关闭 stdin、等进程自然退出；超时则终止进程树</summary>
    public async ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        _stdin.Writer.TryComplete();
        await WaitExitAsync().ConfigureAwait(false);
    }

    /// <summary>释放：关 stdin → 等一小段 → 终止进程树 → 收齐后台任务</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stdin.Writer.TryComplete(); // 先让 writer 自然收尾并关闭 stdin
        await WaitExitAsync().ConfigureAwait(false);
        _cts.Cancel();
        await Task.WhenAll(_writer, _reader, _stderrDrain).ConfigureAwait(false);
        _cts.Dispose();
        _process.Dispose();
    }

    private static string BuildArguments(string modelPath, VadOptions options)
    {
        // 参数写法以 CLI --help 为准；VAD 参数走 --request-option，缺的用 spec 默认。
        return $"--task vad --family firered_vad --model \"{modelPath}\" --mode streaming " +
               $"--audio - --input-format s16le --input-rate 16000 --input-channels 1 " +
               $"--request-option threshold={options.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture)} " +
               $"--request-option min_silence_duration_ms={options.MinSilenceMs}";
    }

    private async Task WriteLoopAsync()
    {
        Stream? stdin = null;
        try
        {
            stdin = _process.StandardInput.BaseStream;
            await foreach (byte[] chunk in _stdin.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await stdin.WriteAsync(chunk, _cts.Token).ConfigureAwait(false);
                await stdin.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            // 关键：关闭 stdin 让 CLI 读到 EOF 自行退出；不关则 WaitExitAsync 永久挂起
            if (stdin != null)
            {
                try { stdin.Close(); }
                catch (IOException) { }
            }
        }
    }

    // stderr 必须持续读走，否则 CLI 输出填满管道缓冲区就会阻塞（等价于死锁）
    private async Task DrainStderrAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await _process.StandardError.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break;
                Log.Debug($"audiocpp_cli vad: {line}");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await _process.StandardOutput.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (TryParseLine(line, out VadEvent? ev)) _events.Writer.TryWrite(ev);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            _events.Writer.TryComplete();
        }
    }

    /// <summary>
    /// 容错解析：兼容 JSON 行（type/sample_index）与纯文本行（SpeechStarted/SpeechEnded + 毫秒时间戳）。
    /// </summary>
    private static bool TryParseLine(string line, [NotNullWhen(true)] out VadEvent? ev)
    {
        ev = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        line = line.Trim();
        if (line.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                string? kind = root.TryGetProperty("type", out JsonElement t) ? t.GetString() :
                    root.TryGetProperty("event", out JsonElement e2) ? e2.GetString() : null;
                double ms = root.TryGetProperty("time_ms", out JsonElement tm) ? tm.GetDouble() :
                    root.TryGetProperty("timestamp_ms", out JsonElement ts) ? ts.GetDouble() : 0;
                return TryKind(kind, (long)(ms * 16), out ev);
            }
            catch (JsonException) { return false; }
        }
        // 纯文本：<marker> <ms>
        string[] parts = line.Split([' ', '\t', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 1)
        {
            long ms = parts.Length >= 2 && long.TryParse(parts[1], out long parsed) ? parsed : 0;
            return TryKind(parts[0], ms * 16, out ev);
        }
        return false;
    }

    private static bool TryKind(string? kind, long sampleIndex, [NotNullWhen(true)] out VadEvent? ev)
    {
        ev = null;
        if (kind == null) return false;
        if (kind.Contains("start", StringComparison.OrdinalIgnoreCase))
            ev = new VadEvent(EVadEventKind.SpeechStarted, sampleIndex);
        else if (kind.Contains("end", StringComparison.OrdinalIgnoreCase))
            ev = new VadEvent(EVadEventKind.SpeechEnded, sampleIndex);
        else return false;
        return true;
    }

    private async Task WaitExitAsync()
    {
        try
        {
            // 带超时：CLI 不认参数/卡住时不能让 Dispose 永远挂起
            await _process.WaitForExitAsync().WaitAsync(ExitGrace).ConfigureAwait(false);
        }
        catch (TimeoutException) { KillTree(); }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { KillTree(); }
        if (!_process.HasExited) KillTree();
    }

    private void KillTree()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
