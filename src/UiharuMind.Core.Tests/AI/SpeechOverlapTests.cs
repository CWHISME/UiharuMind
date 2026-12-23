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

    // 抢话复核的容错相似度：ASR 把回声转写错一两个字（的/得）仍能判回声
    [Fact]
    public void FuzzyOverlap_ToleratesOneCharTypoInEcho()
    {
        string heard = "嗯，你说的对。嗯。";
        string reference = "你说得对，我确实有工具，不过查天气得先知道你在哪儿呀";
        // 逐字二字组只有「你说」命中（1/5），容错后「你说」「的对」「嗯你」命中（3/5）
        Assert.Equal(0.2, SpeechOverlap.Overlap(heard, reference), 3);
        Assert.True(SpeechOverlap.FuzzyOverlap(heard, reference) >= 0.6);
    }

    [Fact]
    public void FuzzyOverlap_SharedTopicOnly_IsNotEcho()
    {
        string heard = "请告诉我，天气怎么样？";
        string reference = "嗯，那咱们就继续吧～不过天气这事儿，我还是需要知道你所在的城市才能查";
        Assert.True(SpeechOverlap.Overlap(heard, reference) < 0.6);
        Assert.True(SpeechOverlap.FuzzyOverlap(heard, reference) < 0.6);
    }

    [Fact]
    public void FuzzyOverlap_TooShortHeard_ReturnsZero()
    {
        // 两字短句不参与容错匹配（避免偶发尾字命中误判）
        Assert.Equal(0.0, SpeechOverlap.FuzzyOverlap("停下", "你先等一下再告诉我"));
        Assert.Equal(0.0, SpeechOverlap.FuzzyOverlap("", "你说得对"));
    }

    [Fact]
    public void FuzzyOverlap_SameSentence_IsOne()
    {
        Assert.Equal(1.0, SpeechOverlap.FuzzyOverlap("今天天气真不错", "今天天气真不错"));
    }

    [Fact]
    public void LcsOverlap_ToleratesMisrecognizedEcho()
    {
        // 同句尾差两字仍能保持高覆盖，按 heard 长度归一
        Assert.Equal(1.0, SpeechOverlap.LcsOverlap("今天天气真不错", "今天天气真不错"));
        double partial = SpeechOverlap.LcsOverlap("我直接买盆儿你一个", "我直接帮你查不");
        Assert.True(partial >= 0.35 && partial < 0.6, $"期望 0.35..0.6，实际 {partial:F2}");
        Assert.True(SpeechOverlap.LcsOverlap("帮我查天气", "我直接帮你查不") < 0.6);
    }

    [Theory]
    [InlineData("停一下", true)]
    [InlineData("等一下", true)]
    [InlineData("别说了", true)]
    [InlineData("Stop!", true)]
    [InlineData("你看。", false)]
    [InlineData("什么？", false)]
    [InlineData("嗯，我。", false)]
    public void HasInterruptCommand_RecognizesShortCommands(string heard, bool expected)
    {
        Assert.Equal(expected, SpeechOverlap.HasInterruptCommand(heard));
    }

    [Theory]
    [InlineData("小晴，帮我查下天气。", true)]
    [InlineData("那个小晴今天怎么样", true)]
    [InlineData("帮我查下天气。", false)]
    [InlineData("今天天气真不错", false)]
    [InlineData("", false)]
    public void ContainsWakeWord_MatchesNormalizedText(string heard, bool expected)
    {
        Assert.Equal(expected, SpeechOverlap.ContainsWakeWord(heard, ["小晴", "Uiharu"]));
    }

    [Fact]
    public void ContainsWakeWord_IgnoresTooShortWordsAndCase()
    {
        Assert.False(SpeechOverlap.ContainsWakeWord("你好", ["你"])); // 单字名不作唤醒词
        Assert.True(SpeechOverlap.ContainsWakeWord("ui haru, help me", ["Uiharu"]));
    }

    [Theory]
    [InlineData("小晴，帮我查下天气。", "帮我查下天气。")]
    [InlineData("小晴", "")]
    [InlineData("小晴。", "")]
    [InlineData("Uiharu, what's the weather?", "what's the weather?")]
    [InlineData("帮我查下天气。", "帮我查下天气。")]
    public void StripWakeWords_RemovesWakeWordAndLeadingPunctuation(string text, string expected)
    {
        Assert.Equal(expected, SpeechOverlap.StripWakeWords(text, ["小晴", "Uiharu"]));
    }

    [Fact]
    public void LcsOverlap_TooShortOrEmpty_ReturnsZero()
    {
        Assert.Equal(0.0, SpeechOverlap.LcsOverlap("停", "你先等一下再告诉我"));
        Assert.Equal(0.0, SpeechOverlap.LcsOverlap("", "你说得对"));
        Assert.Equal(0.0, SpeechOverlap.LcsOverlap("你说得对", "，。！"));
    }

    [Fact]
    public void IsCrossLanguageHallucination_DetectsScriptMismatch()
    {
        string cjk = "今天天气真不错";
        string latin = "When the last one day out.";
        Assert.True(SpeechOverlap.IsCrossLanguageHallucination(latin, cjk));
        Assert.True(SpeechOverlap.IsCrossLanguageHallucination("你好你好的", "today the weather is nice"));
        Assert.False(SpeechOverlap.IsCrossLanguageHallucination(cjk, cjk));
        Assert.False(SpeechOverlap.IsCrossLanguageHallucination("hello world", "hello there"));
        Assert.False(SpeechOverlap.IsCrossLanguageHallucination(latin, ""));
        Assert.False(SpeechOverlap.IsCrossLanguageHallucination("嗯", cjk)); // heard 无拉丁也不算跨语种
    }
}
