using System.Globalization;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// audio.cpp Smart Turn 语义判停：stdout 解析容错与模型定位。
/// 本机缺 smart_turn 模型，不跑真实 CLI 推理
/// </summary>
public class AudioCppSmartTurnDetectorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"uiharu-smart-turn-{Guid.NewGuid():N}");

    public AudioCppSmartTurnDetectorTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, true);
    }

    [Fact]
    public void Parse_StandardOutput_ReadsCompleteAndProbability()
    {
        const string stdout = "{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":0.57}}}";

        bool parsed = AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result);

        Assert.True(parsed);
        Assert.Equal(true, result.Complete);
        Assert.Equal(0.57, result.Probability, 10);
    }

    [Fact]
    public void Parse_JsonAfterLogLines_StillReadsResult()
    {
        string stdout = "[info] loading model smart-turn-v3.2-f32.gguf\n" +
                        "[info] backend cpu\n" +
                        "{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":false,\"probability\":0.13}}}\n" +
                        "[info] done\n";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(false, result.Complete);
        Assert.Equal(0.13, result.Probability, 10);
    }

    [Fact]
    public void Parse_KeyEqualsForm_StillReadsResult()
    {
        const string stdout = "custom_schema_output={\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":0.92}}";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(true, result.Complete);
        Assert.Equal(0.92, result.Probability, 10);
    }

    [Fact]
    public void Parse_MultilineIndentedJson_StillReadsResult()
    {
        string stdout = "log line\r\n{\r\n  \"custom_schema_output\": {\r\n    \"schema\": \"smart_turn.v1\",\r\n" +
                        "    \"data\": {\r\n      \"complete\": true,\r\n      \"probability\": 0.75\r\n    }\r\n  }\r\n}\r\n";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(true, result.Complete);
        Assert.Equal(0.75, result.Probability, 10);
    }

    [Fact]
    public void Parse_FirstCandidateBroken_UsesNextValidCandidate()
    {
        string stdout = "custom_schema_output=not-json\n" +
                        "custom_schema_output={\"schema\":\"smart_turn.v1\",\n" +
                        "{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":0.61}}}";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(true, result.Complete);
        Assert.Equal(0.61, result.Probability, 10);
    }

    [Fact]
    public void Parse_ExtraFieldsAndTrailingText_StillReadsResult()
    {
        const string stdout = "{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":" +
                              "{\"complete\":false,\"probability\":0.4,\"note\":\"a } brace in string\"}},\"extra\":1} trailing text";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(false, result.Complete);
        Assert.Equal(0.4, result.Probability, 10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no json here")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\"}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"probability\":0.5}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":\"true\",\"probability\":0.5}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":1,\"probability\":0.5}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":\"0.5\"}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":1.2}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":-0.1}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"other.v1\",\"data\":{\"complete\":true,\"probability\":0.5}}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":[]}}")]
    [InlineData("{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":true,\"probability\":0.5}")]
    [InlineData("{\"error\":\"model load failed\"}")]
    public void Parse_MissingOrInvalid_ReturnsFalseAndUnknown(string? stdout)
    {
        Assert.False(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(SemanticTurnResult.Unknown, result);
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.499, false)]
    [InlineData(0.5, false)]
    [InlineData(0.501, true)]
    [InlineData(1.0, true)]
    public void Parse_ProbabilityBoundaries_PreservesCliDecision(double probability, bool complete)
    {
        string number = probability.ToString("R", CultureInfo.InvariantCulture);
        string stdout = $"{{\"custom_schema_output\":{{\"schema\":\"smart_turn.v1\",\"data\":" +
                        $"{{\"complete\":{(complete ? "true" : "false")},\"probability\":{number}}}}}}}";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.Equal(complete, result.Complete);
        Assert.Equal(probability, result.Probability, 10);
    }

    [Fact]
    public void Parse_CompleteFalse_IsNotUnknown()
    {
        const string stdout = "{\"custom_schema_output\":{\"schema\":\"smart_turn.v1\",\"data\":{\"complete\":false,\"probability\":0.08}}}";

        Assert.True(AudioCppSmartTurnDetector.TryParseResult(stdout, out SemanticTurnResult result));
        Assert.False(result.Complete is null);
        Assert.Equal(false, result.Complete);
        Assert.Equal(0.08, result.Probability, 10);
        Assert.NotEqual(SemanticTurnResult.Unknown, result);
    }

    [Fact]
    public async Task DetectAsync_WhenUnavailable_ReturnsUnknownWithoutThrowing()
    {
        using AudioCppSmartTurnDetector detector = new(
            Path.Combine(_directory, "missing_cli.exe"), Path.Combine(_directory, "missing.gguf"));

        Assert.False(detector.IsAvailable);
        SemanticTurnResult result = await detector.DetectAsync(new byte[320], CancellationToken.None);

        Assert.Equal(SemanticTurnResult.Unknown, result);
        Assert.Equal(-1, detector.LastElapsedMs);
    }

    [Fact]
    public async Task DetectAsync_EmptyPcm_ReturnsUnknown()
    {
        (string cli, string model) = CreateDummyFiles();
        using AudioCppSmartTurnDetector detector = new(cli, model);

        Assert.True(detector.IsAvailable);
        SemanticTurnResult result = await detector.DetectAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.Equal(SemanticTurnResult.Unknown, result);
        Assert.Equal(-1, detector.LastElapsedMs);
    }

    [Fact]
    public async Task DetectAsync_AlreadyCanceled_ReturnsUnknownWithoutThrowing()
    {
        (string cli, string model) = CreateDummyFiles();
        using AudioCppSmartTurnDetector detector = new(cli, model);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        SemanticTurnResult result = await detector.DetectAsync(new byte[320], cts.Token);

        Assert.Equal(SemanticTurnResult.Unknown, result);
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    public void Ctor_ThresholdOutOfRange_Throws(float threshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new AudioCppSmartTurnDetector("cli", "model", threshold);
        });
    }

    [Fact]
    public void LocateSmartTurnModelIn_FindsNestedModel()
    {
        string expected = Path.Combine(_directory, "Smart-Turn-v3-GGUF", "smart-turn-v3.2-f32.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(expected)!);
        File.WriteAllBytes(expected, []);
        File.WriteAllBytes(Path.Combine(_directory, "qwen3-asr-0.6b-q8_0.gguf"), []);
        File.WriteAllBytes(Path.Combine(_directory, "firered-vad.gguf"), []);

        Assert.Equal(expected, AudioCppCliLocator.LocateSmartTurnModelIn(_directory));
    }

    [Fact]
    public void LocateSmartTurnModelIn_NoSmartTurnModel_ReturnsNull()
    {
        File.WriteAllBytes(Path.Combine(_directory, "firered-vad.gguf"), []);
        File.WriteAllBytes(Path.Combine(_directory, "smart-tts.gguf"), []);
        File.WriteAllBytes(Path.Combine(_directory, "turn-classifier.bin"), []);

        Assert.Null(AudioCppCliLocator.LocateSmartTurnModelIn(_directory));
    }

    [Fact]
    public void LocateSmartTurnModelIn_MissingRoot_ReturnsNull()
    {
        Assert.Null(AudioCppCliLocator.LocateSmartTurnModelIn(Path.Combine(_directory, "nope")));
        Assert.Null(AudioCppCliLocator.LocateSmartTurnModelIn(null));
    }

    private (string Cli, string Model) CreateDummyFiles()
    {
        string cli = Path.Combine(_directory, AudioCppCliLocator.CliFileName);
        string model = Path.Combine(_directory, "smart-turn-v3.2-f32.gguf");
        File.WriteAllBytes(cli, []);
        File.WriteAllBytes(model, []);
        return (cli, model);
    }
}
