using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// audio.cpp CLI 语义判停（Smart Turn v3.2）：每次判定把最近 8 秒 16 kHz 单声道 PCM16LE 包成临时 WAV，
/// 起一次 <c>audiocpp_cli --task turn --family smart_turn</c> 离线进程，读 stdout 里的 <c>custom_schema_output</c>。
/// 起进程不便宜，判定串行化；解析不到、超时、取消或异常一律返回 <see cref="SemanticTurnResult.Unknown"/>。
/// </summary>
public sealed class AudioCppSmartTurnDetector : ISemanticTurnDetector, IDisposable
{
    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int MaxAudioSeconds = 8;
    private const int MaxAudioBytes = SampleRate * Channels * 2 * MaxAudioSeconds;
    private const string SchemaName = "smart_turn.v1";
    private const string CustomSchemaKey = "custom_schema_output";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(4000);
    private static readonly TimeSpan ReadGrace = TimeSpan.FromMilliseconds(500);

    private readonly string _cliPath;
    private readonly string _modelPath;
    private readonly float _threshold;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastElapsedMs = -1; //最近一次成功判定耗时（毫秒）

    /// <summary>
    /// 按指定 CLI 与模型构造（应用装配走 <see cref="TryCreate"/>）
    /// </summary>
    /// <param name="cliPath">audiocpp_cli 可执行文件</param>
    /// <param name="modelPath">Smart Turn gguf 模型</param>
    /// <param name="threshold">判为说完的概率阈值（0..1）</param>
    /// <param name="timeout">单次判定超时；null 或非正数用默认 4 秒</param>
    public AudioCppSmartTurnDetector(string cliPath, string modelPath, float threshold = 0.5f, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (threshold is < 0f or > 1f) throw new ArgumentOutOfRangeException(nameof(threshold));
        _cliPath = cliPath;
        _modelPath = modelPath;
        _threshold = threshold;
        _timeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
    }

    /// <summary>CLI 与模型都存在才可用</summary>
    public bool IsAvailable => File.Exists(_cliPath) && File.Exists(_modelPath);

    /// <summary>最近一次成功判定的耗时（毫秒）；还没成功过为 -1</summary>
    public long LastElapsedMs => Interlocked.Read(ref _lastElapsedMs);

    /// <summary>
    /// 从在用引擎定位 CLI 与 Smart Turn 模型；缺一返回 null（调用方不启用语义判停）
    /// </summary>
    /// <param name="engine">audio.cpp 引擎</param>
    /// <param name="threshold">判为说完的概率阈值（0..1）</param>
    /// <param name="timeout">单次判定超时；null 用默认 4 秒</param>
    /// <returns>检测器；不可用为 null</returns>
    public static AudioCppSmartTurnDetector? TryCreate(AudioCppEngine engine, float threshold = 0.5f, TimeSpan? timeout = null)
    {
        string? cli = AudioCppCliLocator.LocateCli(engine);
        string? model = AudioCppCliLocator.LocateSmartTurnModel(engine);
        if (cli == null || model == null || !File.Exists(cli) || !File.Exists(model)) return null;
        return new AudioCppSmartTurnDetector(cli, model, threshold, timeout);
    }

    /// <summary>
    /// 判定这段音频是否说完
    /// </summary>
    /// <param name="pcm16Le">16 kHz 单声道 PCM16LE，只取最近 8 秒</param>
    /// <param name="cancellationToken">取消</param>
    /// <returns>判定结果；失败为 Unknown</returns>
    public async Task<SemanticTurnResult> DetectAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        if (pcm16Le.IsEmpty || !IsAvailable) return SemanticTurnResult.Unknown;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SemanticTurnResult.Unknown;
        }

        try
        {
            return await DetectCoreAsync(pcm16Le, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SemanticTurnResult.Unknown;
        }
        catch (Exception e)
        {
            Log.Warning($"smart_turn detect failed: {e.Message}");
            return SemanticTurnResult.Unknown;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>
    /// 从 CLI stdout 里找 <c>custom_schema_output</c> 对应的 schema 对象并读 data.complete/probability；
    /// 容忍前后日志行、<c>:</c> 或 <c>=</c> 连接、多行 JSON 与多次出现（跳过坏的取下一个好的）
    /// </summary>
    /// <param name="stdout">CLI 标准输出</param>
    /// <param name="result">解析结果；失败为 Unknown</param>
    /// <returns>解析成功为 true</returns>
    internal static bool TryParseResult(string? stdout, out SemanticTurnResult result)
    {
        result = SemanticTurnResult.Unknown;
        if (string.IsNullOrWhiteSpace(stdout)) return false;
        int searchFrom = 0;
        while (searchFrom < stdout.Length)
        {
            int keyIndex = stdout.IndexOf(CustomSchemaKey, searchFrom, StringComparison.Ordinal);
            if (keyIndex < 0) return false;
            int cursor = keyIndex + CustomSchemaKey.Length;
            while (cursor < stdout.Length && char.IsWhiteSpace(stdout[cursor])) cursor++;
            // JSON 键带引号：跳过结束引号再找冒号/等号
            if (cursor < stdout.Length && stdout[cursor] == '"') cursor++;
            while (cursor < stdout.Length && char.IsWhiteSpace(stdout[cursor])) cursor++;
            if (cursor < stdout.Length && stdout[cursor] is ':' or '=')
            {
                cursor++;
                while (cursor < stdout.Length && char.IsWhiteSpace(stdout[cursor])) cursor++;
                if (cursor < stdout.Length && stdout[cursor] == '{' &&
                    TryParseSchemaObject(stdout.AsSpan(cursor), out result))
                    return true;
            }

            searchFrom = keyIndex + 1;
        }

        return false;
    }

    private async Task<SemanticTurnResult> DetectCoreAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        //模型只看最近 8 秒；短于此的由模型左补静音，这里只裁长
        ReadOnlyMemory<byte> window = pcm16Le.Length > MaxAudioBytes ? pcm16Le[^MaxAudioBytes..] : pcm16Le;
        byte[] wav = WavEncoder.WrapPcm16(window.Span, SampleRate, Channels);
        string wavPath = Path.Combine(Path.GetTempPath(), $"uiharu-smart-turn-{Guid.NewGuid():N}.wav");
        try
        {
            await File.WriteAllBytesAsync(wavPath, wav, cancellationToken).ConfigureAwait(false);
            long startedAt = Stopwatch.GetTimestamp();
            CliRunResult run = await RunCliAsync(wavPath, cancellationToken).ConfigureAwait(false);
            if (!run.Succeeded) return SemanticTurnResult.Unknown;
            if (!TryParseResult(run.Stdout, out SemanticTurnResult result))
            {
                Log.Debug($"smart_turn parse failed: exit={run.ExitCode} stdout={Truncate(run.Stdout, 200)} stderr={Truncate(run.Stderr, 200)}");
                return SemanticTurnResult.Unknown;
            }

            long elapsedMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            Interlocked.Exchange(ref _lastElapsedMs, elapsedMs);
            Log.Debug($"smart_turn complete={result.Complete} probability={result.Probability.ToString("0.###", CultureInfo.InvariantCulture)} elapsed_ms={elapsedMs}");
            return result;
        }
        finally
        {
            TryDelete(wavPath);
        }
    }

    private async Task<CliRunResult> RunCliAsync(string wavPath, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = _cliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--task");
        startInfo.ArgumentList.Add("turn");
        startInfo.ArgumentList.Add("--family");
        startInfo.ArgumentList.Add("smart_turn");
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(_modelPath);
        startInfo.ArgumentList.Add("--backend");
        startInfo.ArgumentList.Add("cpu");
        startInfo.ArgumentList.Add("--audio");
        startInfo.ArgumentList.Add(wavPath);
        startInfo.ArgumentList.Add("--request-option");
        startInfo.ArgumentList.Add($"threshold={_threshold.ToString(CultureInfo.InvariantCulture)}");

        using Process process = new() { StartInfo = startInfo };
        if (!process.Start()) return new CliRunResult(false, -1, string.Empty, string.Empty);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            timedOut = !cancellationToken.IsCancellationRequested;
            if (timedOut) Log.Warning($"smart_turn timeout after {_timeout.TotalMilliseconds:0} ms; process killed");
        }

        //被 kill 的进程管道随之关闭，读任务很快收尾；留宽限免得卡死
        string[] outputs = await Task.WhenAll(AwaitReadAsync(stdoutTask), AwaitReadAsync(stderrTask)).ConfigureAwait(false);
        string stdout = outputs[0];
        string stderr = outputs[1];
        if (timedOut || cancellationToken.IsCancellationRequested)
            return new CliRunResult(false, -1, stdout, stderr);

        int exitCode = process.ExitCode;
        if (exitCode != 0)
        {
            Log.Warning($"smart_turn cli exit={exitCode}: {Truncate(stderr, 200)}");
            return new CliRunResult(false, exitCode, stdout, stderr);
        }

        return new CliRunResult(true, exitCode, stdout, stderr);
    }

    private static bool TryParseSchemaObject(ReadOnlySpan<char> start, out SemanticTurnResult result)
    {
        result = SemanticTurnResult.Unknown;
        int end = FindObjectEnd(start);
        if (end < 0) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(start[..end].ToString());
            return TryReadSchema(doc.RootElement, out result);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadSchema(JsonElement root, out SemanticTurnResult result)
    {
        result = SemanticTurnResult.Unknown;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("schema", out JsonElement schema) &&
            (schema.ValueKind != JsonValueKind.String || schema.GetString() != SchemaName)) return false;
        if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object) return false;
        if (!data.TryGetProperty("complete", out JsonElement complete) ||
            complete.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        if (!data.TryGetProperty("probability", out JsonElement probability) ||
            probability.ValueKind != JsonValueKind.Number ||
            !probability.TryGetDouble(out double value) ||
            !double.IsFinite(value) || value is < 0 or > 1) return false;
        result = new SemanticTurnResult(complete.GetBoolean(), value);
        return true;
    }

    //从 '{' 起找配对的 '}'（跳过字符串里的括号与转义），返回对象结束后的下标；不闭合为 -1
    private static int FindObjectEnd(ReadOnlySpan<char> text)
    {
        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            if (c == '"') inString = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i + 1;
        }

        return -1;
    }

    private static async Task<string> AwaitReadAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.WaitAsync(ReadGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (NotSupportedException) { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= maxLength ? oneLine : oneLine[..maxLength] + "…";
    }

    private readonly record struct CliRunResult(bool Succeeded, int ExitCode, string Stdout, string Stderr);
}
