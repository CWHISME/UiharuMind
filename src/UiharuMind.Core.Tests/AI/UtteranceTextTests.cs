using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>MostStar 翻译过来的文本判定：三态闭合、疑问信号、续接词、片段拼接、噪声/乱码/附和词</summary>
public class UtteranceTextTests
{
    [Theory]
    [InlineData("你好，今天天气怎么样？")]
    [InlineData("今天天气怎么样。")] // 没问号但有疑问词
    [InlineData("今天天气怎么样")]
    [InlineData("这个怎么用")] // 没标点但强疑问
    [InlineData("你吃饭了吗？")]
    [InlineData("你确定吗？")]
    [InlineData("这个怎么弄。")]
    [InlineData("帮我查一下明天什么时候下雨？")]
    [InlineData("What is this?")]
    [InlineData("你今天怎么样")]
    public void Classify_Closed_RequiresTerminalAndQuestionCue(string text)
    {
        Assert.Equal(EUtteranceClosure.Closed, UtteranceText.Classify(text));
        Assert.True(UtteranceText.IsStructurallyComplete(text));
    }

    [Theory]
    [InlineData("你好，今天天气。")]
    [InlineData("帮我查一下明天的天气。")]
    [InlineData("今天天气不错。")]
    [InlineData("快点走吧")]
    [InlineData("别动了!")]
    [InlineData("这个嘛……")]
    [InlineData("And yeah.")]
    [InlineData("没什么。")]
    [InlineData("继续。")]
    [InlineData("帮我介绍一下北京。")] // 祈使句不算疑问，等 join 窗口
    public void Classify_Statement_IsTerminalButNoQuestionCue(string text)
    {
        Assert.Equal(EUtteranceClosure.Statement, UtteranceText.Classify(text));
        Assert.False(UtteranceText.IsStructurallyComplete(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("你可以先查一下当")]
    [InlineData("有那个暖气打开")]
    [InlineData("因为")]
    [InlineData("我觉得还行，但是")]
    [InlineData("然后")]
    [InlineData("我想问一下")]
    [InlineData("And yeah")]
    [InlineData("他说：“你好。”")]
    public void Classify_Incomplete_NoTerminalOrHalfSentenceTail(string text)
    {
        Assert.Equal(EUtteranceClosure.Incomplete, UtteranceText.Classify(text));
    }

    [Fact]
    public void Classify_DeclarativeOverride_QuestionWordNotTreatedAsClosed()
    {
        // 带疑问词但是陈述否决（「我也没想明白怎么弄。」→ 陈述）
        Assert.Equal(EUtteranceClosure.Statement, UtteranceText.Classify("我也没想明白怎么弄。"));
    }

    [Theory]
    [InlineData("就比如说这样", true)]
    [InlineData("换句话说，这个也一样", true)]
    [InlineData("今天天气不错", false)]
    public void StartsWithContinuation_DetectsContinuationPrefix(string text, bool expected)
    {
        Assert.Equal(expected, UtteranceText.StartsWithContinuation(text));
    }

    [Fact]
    public void JoinFragments_DedupesSuffixPrefixOverlap()
    {
        Assert.Equal("你好，今天天气怎么样？",
            UtteranceText.JoinFragments(["你好，今天天气", "今天天气怎么样？"]));
        Assert.Equal("hello world again",
            UtteranceText.JoinFragments(["hello world", "world again"]));
        Assert.Equal("你好世界", UtteranceText.JoinFragments(["你好世界", "你好世界"]));
        Assert.Equal("你好再见", UtteranceText.JoinFragments(["你好", "再见"]));
    }

    [Fact]
    public void SuffixPrefixOverlapLength_RequiresSignificantOverlap()
    {
        Assert.Equal(4, UtteranceText.SuffixPrefixOverlapLength("你好，今天天气", "今天天气怎么样"));
        // 两个字的短重叠不够信息量，不去重
        Assert.Equal(0, UtteranceText.SuffixPrefixOverlapLength("你好世界", "世界"));
    }

    [Theory]
    [InlineData("哦，好的。", true)]
    [InlineData("嗯嗯，行。", true)]
    [InlineData("好的没问题", true)]
    [InlineData("今天天气不错", false)]
    public void IsAckOnly_DetectsBackchannel(string text, bool expected)
    {
        Assert.Equal(expected, UtteranceText.IsAckOnly(text));
    }

    [Theory]
    [InlineData("小爱同学", true)]
    [InlineData("打开空调", true)]
    [InlineData("Hey Siri", true)]
    [InlineData("今天天气不错", false)]
    public void IsAsrNoiseText_DetectsWakeWord(string text, bool expected)
    {
        Assert.Equal(expected, UtteranceText.IsAsrNoiseText(text));
    }

    [Theory]
    [InlineData("xxxx xxxx xxxx", true)]
    [InlineData("the the dthe 我个我这r", true)]
    [InlineData("今天天气不错", false)]
    [InlineData("What is this?", false)]
    public void LooksLikeAsrGarbage_DetectsGarbage(string text, bool expected)
    {
        Assert.Equal(expected, UtteranceText.LooksLikeAsrGarbage(text));
    }

    [Theory]
    [InlineData("嗯嗯")]
    [InlineData("好的")]
    [InlineData("OK")]
    [InlineData("咳")]
    [InlineData("，。")]
    [InlineData("小爱同学")]
    public void IsNoiseOrAck_TrueForNoiseOrFiller(string text)
    {
        Assert.True(UtteranceText.IsNoiseOrAck(text));
    }

    [Theory]
    [InlineData("你可以先查一下")]
    [InlineData("你好")]
    [InlineData("继续")]
    [InlineData("嗯，你说的对。嗯。")] // 回声错字句：该由容错重叠拦，不当噪声丢掉
    public void IsNoiseOrAck_FalseForRealSpeech(string text)
    {
        Assert.False(UtteranceText.IsNoiseOrAck(text));
    }
}
