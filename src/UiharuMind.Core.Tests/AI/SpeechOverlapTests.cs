using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>M3 抢话复核的纯文本判定：CJK 二字组 / 拉丁词重叠、空串、阈值边界与填充词表</summary>
public class SpeechOverlapTests
{
    [Fact]
    public void Overlap_CjkBigrams_SameSentenceIsOne()
    {
        Assert.Equal(1.0, SpeechOverlap.Overlap("今天天气真不错", "今天天气真不错"));
    }

    [Fact]
    public void Overlap_CjkBigrams_PartialOverlap()
    {
        // 听："今天天气" → 二字组 {今天,天天,天气}；参考："今天天气真不错" → 含这三个
        // min(|A|,|B|)=3，交集 3 → 1.0（短句完全被参考覆盖即回声）
        Assert.Equal(1.0, SpeechOverlap.Overlap("今天天气", "今天天气真不错"));
        // 听："今天很好" → {今天,天很,很好}；参考："今天天气真不错" 只含"今天" → 1/3
        Assert.Equal(1.0 / 3, SpeechOverlap.Overlap("今天很好", "今天天气真不错"), 3);
    }

    [Fact]
    public void Overlap_LatinWords_IgnoresPunctuationAndCase()
    {
        Assert.Equal(1.0, SpeechOverlap.Overlap("Hello, world!", "hello world"));
        Assert.Equal(0.5, SpeechOverlap.Overlap("hello there", "hello world"), 3);
    }

    [Fact]
    public void Overlap_EmptyInputs_AreZero()
    {
        Assert.Equal(0.0, SpeechOverlap.Overlap("", "今天天气真不错"));
        Assert.Equal(0.0, SpeechOverlap.Overlap("今天天气真不错", null));
        Assert.Equal(0.0, SpeechOverlap.Overlap("，。！", "今天天气真不错"));
    }

    [Fact]
    public void Overlap_ThresholdBoundary_IsInclusive()
    {
        // 构造 2/3 ≈ 0.667 ≥ 0.6，且 1/3 ≈ 0.333 < 0.6
        double above = SpeechOverlap.Overlap("甲乙丙丁", "甲乙丙戊");
        Assert.Equal(2.0 / 3, above, 3);
        Assert.True(above >= 0.6);
        double below = SpeechOverlap.Overlap("甲乙丙丁", "甲乙戊己");
        Assert.Equal(1.0 / 3, below, 3);
        Assert.True(below < 0.6);
    }

    [Theory]
    [InlineData("嗯")]
    [InlineData("嗯嗯")]
    [InlineData("哦哦哦")]
    [InlineData("好的")]
    [InlineData("对")]
    [InlineData("OK")]
    [InlineData("okay!")]
    [InlineData("hmm")]
    [InlineData("alright")]
    [InlineData("   ")]
    public void IsFillerOnly_TrueForFillers(string text)
    {
        Assert.True(SpeechOverlap.IsFillerOnly(text));
    }

    [Theory]
    [InlineData("嗯，等一下")]
    [InlineData("好的，我们开始")]
    [InlineData("停下")]
    [InlineData("hello")]
    public void IsFillerOnly_FalseForRealSpeech(string text)
    {
        Assert.False(SpeechOverlap.IsFillerOnly(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("!?")]
    [InlineData("嗯")]
    [InlineData("a")]
    public void IsTooShort_TrueUnderTwoNormalizedChars(string text)
    {
        Assert.True(SpeechOverlap.IsTooShort(text));
    }

    [Theory]
    [InlineData("你好")]
    [InlineData("go")]
    public void IsTooShort_FalseFromTwoChars(string text)
    {
        Assert.False(SpeechOverlap.IsTooShort(text));
    }
}
