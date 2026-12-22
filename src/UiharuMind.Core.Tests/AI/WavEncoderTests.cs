using System.Buffers.Binary;
using System.Net;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// 录音编成 WAV、裸 PCM 补文件头；音频服务的错误体拆成状态码与种类
/// </summary>
public class WavEncoderTests
{
    [Fact]
    public void Encode_WritesPcm16Header_AndClampsSamples()
    {
        byte[] wav = WavEncoder.Encode([0f, 1f, -1f, 2f], 16000, 1);

        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20))); //PCM
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(32000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(46)));
        Assert.Equal(-short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(48)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(50))); //超出范围截断
    }

    [Fact]
    public void WrapPcm16_DropsHalfSample()
    {
        byte[] wav = WavEncoder.WrapPcm16([1, 2, 3], 24000, 1);

        Assert.Equal(46, wav.Length);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    [Theory]
    [InlineData(16000, 1)]
    [InlineData(48000, 1)]
    [InlineData(48000, 2)]
    public void ReadFormat_ReadsRateAndChannels_WithoutDecoding(int sampleRate, int channels)
    {
        // 流式 TTS 输出格式探测：voxcpm1 16k 单声道、voxcpm2 48k 单声道、moss_tts_nano 48k 双声道
        byte[] wav = WavEncoder.Encode(new float[channels * 8], sampleRate, channels);

        Assert.True(WavDecoder.TryReadFormat(wav, out int rate, out int ch));
        Assert.Equal(sampleRate, rate);
        Assert.Equal(channels, ch);
    }

    [Fact]
    public void ReadFormat_RejectsNonWavAndNonPcm()
    {
        Assert.False(WavDecoder.TryReadFormat("not a wav"u8, out _, out _));
        byte[] wav = WavEncoder.Encode(new float[8], 16000, 1);
        wav[20] = 3; //格式标签不是 PCM(1)
        Assert.False(WavDecoder.TryReadFormat(wav, out _, out _));
    }

    [Theory]
    [InlineData("""{"error":{"message":"cannot load","type":"insufficient_memory"}}""", "cannot load", "insufficient_memory")]
    [InlineData("""{"error":{"message":"bad voice"}}""", "bad voice", null)]
    [InlineData("oops", "Audio request failed: 503 oops", null)]
    public void ServiceError_ParsesOpenAiErrorBody(string body, string message, string? type)
    {
        AudioServiceException e = AudioServiceException.FromResponse(HttpStatusCode.ServiceUnavailable, body);

        Assert.Equal(message, e.Message);
        Assert.Equal(type, e.ErrorType);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, e.StatusCode);
    }
}
