using UiharuMind.Core.AI.Execution.Assembly;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 同一档配多个模型时优先挑空闲、全忙才依次取（ADR 0111 及其忙闲修订）。
///
/// 钉住的是四件事：<b>空闲优先</b>（从游标起点起跳过忙的，挑第一条空闲的）、
/// <b>全忙退回轮转</b>（不是 null——null 会错误地跟随主代理）、<b>跳过钉不住的</b>
/// （本地模型没起来/名字写错不该让整档回落）、以及<b>档与档之间互不干扰</b>
/// （通用档的游标推进不该把探索档往前带）。忙闲只改变挑哪条，不改变一次派活推进一张票。
///
/// 游标是进程级静态状态，所以本类与 <see cref="SubAgentModelChooserTests"/> 同属一个
/// xUnit collection（并行跑会互相抢同一个游标，变成随机失败）。
/// </summary>
[Collection("SubAgentModelRotation")]
public class SubAgentModelRotationTests
{
    private static readonly string[] TwoModels = { "model-a", "model-b" };

    /// <summary>钉得住的判据：这里用一个集合模拟"跑得起来的模型"</summary>
    private static Func<string, string?> Only(params string[] usable) =>
        name => usable.Contains(name) ? name : null;

    public SubAgentModelRotationTests() => SubAgentModelRotation.Reset();

    /// <summary>两趟派活落两个模型：这就是「同时开几个子代理不卡」的那一下</summary>
    [Fact]
    public void Next_RotatesInConfiguredOrder()
    {
        string? first = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels));
        string? second = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels));
        string? third = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels));

        Assert.Equal(new[] { "model-a", "model-b", "model-a" }, new[] { first, second, third });
    }

    /// <summary>没配 = 跟随派活者/全局，不该白白推进游标</summary>
    [Fact]
    public void Next_NoCandidates_ReturnsNull()
    {
        Assert.Null(SubAgentModelRotation.Next(ESubAgentType.General, Array.Empty<string>(), Only(TwoModels)));
    }

    /// <summary>
    /// 钉不住的那一条跳过，而不是让整档回落：配了三个只起来一个，就该一直落在起来的那个上。
    /// 依次循环三趟都要有结果，不能因为轮到了坏的那条就交出 null。
    /// </summary>
    [Fact]
    public void Next_SkipsUnusableCandidates()
    {
        string[] candidates = { "dead-1", "alive", "dead-2" };

        string?[] picked =
        [
            SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only("alive")),
            SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only("alive")),
            SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only("alive")),
        ];

        Assert.Equal(new[] { "alive", "alive", "alive" }, picked);
    }

    /// <summary>一条都钉不住：返回 null，由调用方回落派活者/全局模型</summary>
    [Fact]
    public void Next_AllUnusable_ReturnsNull()
    {
        Assert.Null(SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only("alive")));
    }

    /// <summary>游标按档各一份：通用档推了两次，探索与设计档还是从各自的第一条起</summary>
    [Fact]
    public void Next_CursorIsPerSubAgentType()
    {
        SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels));
        SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels));

        Assert.Equal("model-a", SubAgentModelRotation.Next(ESubAgentType.Explorer, TwoModels, Only(TwoModels)));
        Assert.Equal("model-a", SubAgentModelRotation.Next(ESubAgentType.Designer, TwoModels, Only(TwoModels)));
    }

    /// <summary>不是原样回吐候选名：判据做了规范化（如 ModelName 的 trim）时以判据为准</summary>
    [Fact]
    public void Next_ReturnsWhatThePredicateApproves()
    {
        string? picked = SubAgentModelRotation.Next(ESubAgentType.Brain, new[] { " spaced " },
            _ => "spaced");

        Assert.Equal("spaced", picked);
    }

    /// <summary>游标起点那条在忙：跳过它，取环形里第一条空闲的</summary>
    [Fact]
    public void Next_SkipsBusyTakesFirstIdle()
    {
        HashSet<string> busy = ["model-a"];

        string? picked = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels), busy);

        Assert.Equal("model-b", picked);
    }

    /// <summary>环形里两条都忙：退回游标起点那条，而不是交 null 去跟随主代理</summary>
    [Fact]
    public void Next_AllBusy_FallsBackToRotationChoice()
    {
        HashSet<string> busy = ["model-a", "model-b"];

        string? first = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels), busy);
        string? second = SubAgentModelRotation.Next(ESubAgentType.General, TwoModels, Only(TwoModels), busy);

        Assert.Equal(new[] { "model-a", "model-b" }, new[] { first, second });
    }

    /// <summary>
    /// 一条忙、一条钉不住、一条空闲：忙的被跳过、死的被 usable 跳过，落到第三条。
    /// 若忙判据失效会错落 busy 的那条；若 usable 失效会错落钉不住的那条——这条同时钉两边。
    /// </summary>
    [Fact]
    public void Next_BusyAndUnusable_SkipsBoth()
    {
        string[] candidates = ["model-a", "model-b", "model-c"];
        HashSet<string> busy = ["model-a"];

        string? picked = SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only("model-a", "model-c"), busy);

        Assert.Equal("model-c", picked);
    }

    /// <summary>
    /// 游标起点不在第一条时，忙闲判据仍从起点起环形生效。
    /// 三条候选、起点 1（b）忙：若忙判据失效会选 b；若游标没推进（起点 0）会选 a——都落不到 c，
    /// 只有"从起点 1 扫、跳过 b"才得到 c。
    /// </summary>
    [Fact]
    public void Next_BusyScan_WrapsFromCursorStart()
    {
        string[] candidates = ["model-a", "model-b", "model-c"];
        SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only(candidates)); //推进游标到起点 1
        HashSet<string> busy = ["model-b"];

        string? picked = SubAgentModelRotation.Next(ESubAgentType.General, candidates, Only(candidates), busy);

        Assert.Equal("model-c", picked);
    }

    /// <summary>
    /// 忙闲判据作用在 usable 规范化后的名字上：配置里带空格、忙集合里是规范名，仍能对上并跳过。
    /// 若拿原始名去比，' spaced ' 就漏过忙判据、被当成空闲选中——这条正是拦那个错。
    /// </summary>
    [Fact]
    public void Next_MatchesBusyByNormalizedName()
    {
        string[] candidates = [" spaced ", "model-b"];
        HashSet<string> busy = ["spaced"];

        string? picked = SubAgentModelRotation.Next(ESubAgentType.General, candidates,
            name => name.Trim(), busy);

        Assert.Equal("model-b", picked);
    }
}
