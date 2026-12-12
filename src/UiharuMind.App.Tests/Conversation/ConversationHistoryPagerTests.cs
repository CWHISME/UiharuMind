/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Extensions.AI;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 历史开窗的两个状态位。「有更早」错了，顶部那个「加载更早」要么点不出东西、要么该有却不见；
/// 「翻过更早」错了，短会话一进来就挂着「已到会话开头」
/// </summary>
public class ConversationHistoryPagerTests
{
    private sealed class StubHost : IConversationItemActionHost
    {
        public ChatSession? Session => null;
        public bool IsGenerating => false;
        public void Rerun(ChatMessage? input) { }
        public void NotifySessionsChanged() { }
        public void NotifyItemsWired() { }
    }

    private sealed class Fixture
    {
        public ObservableCollection<ConversationItemBase> Items { get; } = new();
        public List<ChatMessage> History { get; } = new();

        /// <summary>为 null 时读 <see cref="History"/>；测试用它模拟「这一刻读不到历史」</summary>
        public IReadOnlyList<ChatMessage>? Unreadable { get; set; }

        public bool IsDisplayed { get; set; } = true;
        public ConversationHistoryPager Pager { get; }

        public Fixture(int messageCount, int maxItems = ConversationItemWindowTrimmer.AgentMaxItems)
        {
            for (int i = 0; i < messageCount; i++)
            {
                History.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"m{i}"));
            }

            ConversationItemSink sink = new(Items);
            ConversationItemActions actions = new(Items, new StubHost(), new RecordingMessageService(), sink);
            ConversationHistoryRenderer renderer = new(sink, actions, () => null, () => false, () => null, () => null);
            Pager = new ConversationHistoryPager(sink, renderer, () => Unreadable ?? History, () => IsDisplayed,
                () => true, () => false, maxItems);
        }
    }

    [Fact]
    public void Replay_ShowsFirstScreenOnly()
    {
        Fixture fixture = new(30);

        fixture.Pager.Replay(fixture.History, liveTail: false);

        Assert.Equal(HistoryWindow.DefaultFirstScreenSize, fixture.Items.Count);
        Assert.True(fixture.Pager.HasEarlierMessages);
        Assert.False(fixture.Pager.HasLoadedEarlier);
    }

    /// <summary>
    /// 对账重放不能把整段历史一次性实体化。窗口起点被推到历史开头、历史又涨到几千条时，
    /// 旧实现从起点画到末尾——非虚拟化列表当场几千条目，UI 冻结、内存暴涨。
    /// 现在只画末尾一个窗口：起点还在末尾一窗之内就保住，否则收到末尾一窗。
    /// </summary>
    [Fact]
    public void ReplayBounded_WithAncientWindowStart_DrawsOnlyOneWindow()
    {
        Fixture fixture = new(4000, maxItems: 25);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.Window.SetStart(1); //模拟冷卸载后锚点失配留下的旧起点

        fixture.Pager.ReplayBounded(fixture.History);

        Assert.Equal(HistoryWindow.DefaultSize, fixture.Items.Count); //整段历史只画了一窗
        Assert.Equal(3990, fixture.Pager.Window.Start); //起点收到末尾一窗之内，不再停在 1
        Assert.Same(fixture.History[^1], fixture.Items[^1].SourceMessage);
    }

    /// <summary>
    /// 有界重放<b>必须画到历史末尾</b>：窗口的语义一直是 [起点, 末尾)，条目就是这一段。
    /// 只按旧起点画一窗、不碰末尾，就等于把「最新那几条」从界面上摘掉；而窗口起点和条目数
    /// 都没留痕，下一拍对账算出同一个缺，再画同一段老内容——界面永远停在那里，
    /// 只有搜索跳到最新才救得回来（实机：会话正常跑，最新消息怎么都不显示）。
    /// </summary>
    [Fact]
    public void ReplayBounded_WithAncientStart_StillDrawsTheTail()
    {
        Fixture fixture = new(4000, maxItems: 25);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.Window.SetStart(1000); //用户往前翻过很多窗之后留下的起点

        fixture.Pager.ReplayBounded(fixture.History);

        Assert.Same(fixture.History[^1], fixture.Items[^1].SourceMessage);
        Assert.Equal(HistoryWindow.DefaultSize, fixture.Items.Count);
        Assert.Equal(3990, fixture.Pager.Window.Start); //起点收到末尾一窗之内，与条目对齐
        Assert.False(fixture.Pager.HasLaterMessages);
    }

    /// <summary>
    /// 画完必须当场收口。上限小于一个窗口时，若漏掉 ReplayBounded 末尾那次 TrimToBudget，
    /// 一个窗口的条目就会整个留在界面上（对账发生在轮末，后面没有消息边界会替我们裁）。
    /// </summary>
    [Fact]
    public void ReplayBounded_OverBudget_TrimsImmediately()
    {
        Fixture fixture = new(4000, maxItems: 5);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.Window.SetStart(3000);

        fixture.Pager.ReplayBounded(fixture.History);

        Assert.True(fixture.Items.Count < HistoryWindow.DefaultSize,
            $"一个窗口画完就该收到上限以内，实际仍为 {fixture.Items.Count} 条（收口没发生）");
    }

    /// <summary>搜索跳转往前续：一次一批，目标进窗就停，不把整段历史一口气画出来</summary>
    [Fact]
    public void LoadEarlierToward_StopsOnceTheTargetIsInTheWindow()
    {
        Fixture fixture = new(200);
        fixture.Pager.Replay(fixture.History, liveTail: false);

        int batches = 0;
        while (fixture.Pager.LoadEarlierToward(100)) batches++;

        Assert.Equal(3, batches); //首屏起点 195,每批 40 条:155 → 115 → 75
        Assert.Equal(75, fixture.Pager.Window.Start);
        Assert.False(fixture.Pager.LoadEarlierToward(150)); //已在窗内
        Assert.True(fixture.Pager.HasLoadedEarlier);
    }

    /// <summary>截断重载：不管跳多远都只画命中附近一小段，窗口脱离末尾</summary>
    [Fact]
    public void JumpTo_RendersOnlyAroundTheTarget()
    {
        Fixture fixture = new(600);
        fixture.Pager.Replay(fixture.History, liveTail: false);

        Assert.True(fixture.Pager.JumpTo(100));

        Assert.Equal(25, fixture.Items.Count); //前 10 条、后 15 条
        Assert.Same(fixture.History[90], fixture.Items[0].SourceMessage);
        Assert.True(fixture.Pager.HasLaterMessages);
        Assert.True(fixture.Pager.HasEarlierMessages);
        Assert.True(fixture.Pager.IsInWindow(100));
        Assert.False(fixture.Pager.IsInWindow(599));
    }

    [Fact]
    public void LoadLater_AppendsUntilTheEndThenReattaches()
    {
        Fixture fixture = new(100);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.JumpTo(10); //[0, 25)

        int batches = 0;
        while (fixture.Pager.HasLaterMessages && fixture.Pager.LoadLater()) batches++;

        Assert.Equal(4, batches); //每批 20 条:45、65、85,最后一批到 100 跟上末尾
        Assert.False(fixture.Pager.HasLaterMessages);
        Assert.False(fixture.Pager.LoadLater());
        Assert.Equal(100, fixture.Items.Count);
        Assert.Same(fixture.History[99], fixture.Items[^1].SourceMessage);
    }

    [Fact]
    public void ReturnToLatest_ReplaysTheTailFirstScreen()
    {
        Fixture fixture = new(300);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        Assert.False(fixture.Pager.ReturnToLatest()); //没脱离就什么都不做

        fixture.Pager.JumpTo(5);
        Assert.True(fixture.Pager.ReturnToLatest());

        Assert.False(fixture.Pager.HasLaterMessages);
        Assert.Equal(HistoryWindow.DefaultFirstScreenSize, fixture.Items.Count);
        Assert.Same(fixture.History[299], fixture.Items[^1].SourceMessage);
    }

    /// <summary>脱离末尾时历史有追加：不接在这一小段后面（中间隔着没画的一段），直接回到最新</summary>
    [Fact]
    public void AppendPersisted_WhileDetached_ReturnsToLatest()
    {
        Fixture fixture = new(300);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.JumpTo(5);
        int returned = 0;
        fixture.Pager.ReturnedToLatest += () => returned++;

        fixture.History.Add(new ChatMessage(ChatRole.User, "新来的"));
        fixture.Pager.AppendPersisted(fixture.History, 300, ownTurn: false, streaming: false);

        Assert.Equal(1, returned);
        Assert.False(fixture.Pager.HasLaterMessages);
        Assert.Same(fixture.History[300], fixture.Items[^1].SourceMessage);
    }

    /// <summary>脱离末尾时删了窗内一条：往后续不跳过前移进窗边界的那条</summary>
    [Fact]
    public void NoteRemoved_WhileDetached_LoadLaterDoesNotSkip()
    {
        Fixture fixture = new(100);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.JumpTo(10); //[0, 25)

        ChatMessage doomed = fixture.History[20];
        fixture.History.RemoveAt(20);
        fixture.Items.Remove(fixture.Items.First(x => ReferenceEquals(x.SourceMessage, doomed))); //删除连卡一起摘
        fixture.Pager.NoteRemoved([20]);
        fixture.Pager.LoadLater(); //[0, 44)

        Assert.Same(fixture.History[24], fixture.Items[24].SourceMessage); //删除前窗外的第一条,没被跳过
        Assert.Same(fixture.History[43], fixture.Items[^1].SourceMessage);
    }

    /// <summary>重试截到窗内某条及之后：窗口接回末尾，不必整窗重放</summary>
    [Fact]
    public void NoteRemoved_TruncatingFromInsideTheWindow_Reattaches()
    {
        Fixture fixture = new(100);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.JumpTo(10); //[0, 25)

        fixture.History.RemoveRange(25, 75);
        fixture.Pager.NoteRemoved(Enumerable.Range(25, 75).ToList());

        Assert.False(fixture.Pager.HasLaterMessages);
        Assert.False(fixture.Pager.ReturnToLatest()); //已经接回末尾,不会再重放
    }

    [Fact]
    public void JumpTo_NearTheEnd_StaysAttached()
    {
        Fixture fixture = new(50);
        fixture.Pager.Replay(fixture.History, liveTail: false);

        fixture.Pager.JumpTo(45);

        Assert.False(fixture.Pager.HasLaterMessages);
        Assert.Same(fixture.History[49], fixture.Items[^1].SourceMessage);
    }

    [Fact]
    public void Replay_ShortSession_HasNothingEarlier()
    {
        Fixture fixture = new(3);

        fixture.Pager.Replay(fixture.History, liveTail: false);

        Assert.Equal(3, fixture.Items.Count);
        Assert.False(fixture.Pager.HasEarlierMessages);
    }

    /// <summary>补齐首窗不是用户往前翻，不该点亮「已到会话开头」</summary>
    [Fact]
    public void FillFirstWindow_DoesNotCountAsLoadingEarlier()
    {
        Fixture fixture = new(30);
        fixture.Pager.Replay(fixture.History, liveTail: false);

        Assert.True(fixture.Pager.FillFirstWindow());

        Assert.Equal(HistoryWindow.DefaultSize, fixture.Items.Count);
        Assert.False(fixture.Pager.HasLoadedEarlier);
    }

    [Fact]
    public void LoadEarlier_UntilStart_ClearsHasEarlier()
    {
        Fixture fixture = new(12);
        fixture.Pager.Replay(fixture.History, liveTail: false);

        while (fixture.Pager.LoadEarlier())
        {
        }

        Assert.Equal(12, fixture.Items.Count);
        Assert.True(fixture.Pager.HasLoadedEarlier);
        Assert.False(fixture.Pager.HasEarlierMessages);
    }

    /// <summary>
    /// 历史来源是现取现用的（会话本体不在缓存、执行者还没挂接都会给出一张空表）。这一眼读不到
    /// 不能当成「已经到开头」：起点一清零，续窗的触发条件就永久不成立，界面卡在「已到会话开头」
    /// 而内容停在半途。实机见过：顶端挂着那一行、滚到顶没有任何反应，切走切回也救不回来
    /// （缓存实例不回放），只能重开会话
    /// </summary>
    [Fact]
    public void LoadEarlier_UnreadableHistory_KeepsTheWindowAndTheFlag()
    {
        Fixture fixture = new(1093);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.FillFirstWindow();
        Assert.True(fixture.Pager.LoadEarlier()); //用户往前翻过一窗
        int start = fixture.Pager.Window.Start;
        int drawn = fixture.Items.Count;

        fixture.Unreadable = []; //这一眼读不到

        Assert.False(fixture.Pager.LoadEarlier());
        Assert.Equal(start, fixture.Pager.Window.Start);
        Assert.True(fixture.Pager.HasEarlierMessages);
        Assert.Equal(drawn, fixture.Items.Count);

        fixture.Unreadable = null; //下一眼读得到，照常续
        Assert.True(fixture.Pager.LoadEarlier());
        Assert.True(fixture.Pager.Window.Start < start);
    }

    /// <summary>脱离末尾时读不到历史：往后续不能把「脱离末尾」解除（ExtendLater(0) 会），窗口与旗标都不动</summary>
    [Fact]
    public void LoadLater_UnreadableHistory_KeepsTheDetachedState()
    {
        Fixture fixture = new(200);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        Assert.True(fixture.Pager.JumpTo(100));
        Assert.True(fixture.Pager.HasLaterMessages);
        int start = fixture.Pager.Window.Start;

        fixture.Unreadable = [];

        Assert.False(fixture.Pager.LoadLater());
        Assert.True(fixture.Pager.HasLaterMessages);
        Assert.Equal(start, fixture.Pager.Window.Start);
    }

    /// <summary>
    /// 脱离末尾时读不到历史：点「回到最新」不能把整窗条目清掉。空表会让 Replay 清屏、起点归零，
    /// 而缓存实例不回放——那这一下就再也回不来了，比原本的错位更狠
    /// </summary>
    [Fact]
    public void ReturnToLatest_UnreadableHistory_KeepsTheItems()
    {
        Fixture fixture = new(200);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        Assert.True(fixture.Pager.JumpTo(100));
        int drawn = fixture.Items.Count;

        fixture.Unreadable = [];

        Assert.False(fixture.Pager.ReturnToLatest());
        Assert.Equal(drawn, fixture.Items.Count);
        Assert.True(fixture.Pager.HasLaterMessages);

        fixture.Unreadable = null; //读得到就照常回去
        Assert.True(fixture.Pager.ReturnToLatest());
        Assert.False(fixture.Pager.HasLaterMessages);
    }

    /// <summary>读不到历史时删了消息：下标修正与解除脱离都无从判起，窗口一律不动</summary>
    [Fact]
    public void NoteRemoved_UnreadableHistory_KeepsTheDetachedState()
    {
        Fixture fixture = new(200);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        Assert.True(fixture.Pager.JumpTo(100));
        int start = fixture.Pager.Window.Start;

        fixture.Unreadable = [];

        fixture.Pager.NoteRemoved([150, 151, 152]);

        Assert.True(fixture.Pager.HasLaterMessages);
        Assert.Equal(start, fixture.Pager.Window.Start);
    }

    /// <summary>不在界面上的实例按后台上限裁，裁完「有更早」要跟着亮</summary>
    [Fact]
    public void TrimToBudget_NotDisplayed_TrimsToBackgroundBudget()
    {
        Fixture fixture = new(40);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        while (fixture.Pager.LoadEarlier())
        {
        }

        fixture.IsDisplayed = false;
        fixture.Pager.TrimToBudget();

        Assert.True(fixture.Items.Count <= ConversationItemWindowTrimmer.DefaultBackgroundMaxItems);
        Assert.True(fixture.Pager.HasEarlierMessages);
    }

    /// <summary>
    /// 主题四分档：传给 Pager 的 maxItems 要真的进到裁剪里。
    /// 30 条超过上限 25 时裁，低于 agent 默认 160 时不该裁——两条一起钉住「透传」而非「默认值碰巧对」。
    /// </summary>
    [Fact]
    public void TrimToBudget_TrimsToTheConfiguredTier_NotTheDefault()
    {
        Fixture tight = new(30, maxItems: 25);
        for (int i = 0; i < 30; i++)
        {
            TextConversationItem item = new(false) { SenderName = "助手", Message = $"m{i}" };
            item.SourceMessage = tight.History[i];
            tight.Items.Add(item);
        }
        tight.Pager.TrimToBudget();
        Assert.True(tight.Items.Count < 30, $"上限 25 应当裁掉一部分，仍为 {tight.Items.Count}");

        Fixture loose = new(30); //默认 agent 档 160
        for (int i = 0; i < 30; i++)
        {
            TextConversationItem item = new(false) { SenderName = "助手", Message = $"m{i}" };
            item.SourceMessage = loose.History[i];
            loose.Items.Add(item);
        }
        loose.Pager.TrimToBudget();
        Assert.Equal(30, loose.Items.Count);
    }

    [Fact]
    public void Reset_ClearsBothFlags()
    {
        Fixture fixture = new(30);
        fixture.Pager.Replay(fixture.History, liveTail: false);
        fixture.Pager.LoadEarlier();

        fixture.Pager.Reset();

        Assert.False(fixture.Pager.HasEarlierMessages);
        Assert.False(fixture.Pager.HasLoadedEarlier);
    }
}
