using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 实时读回复：多气泡切换、IsDone 收尾、生成结束收尾、取消。
/// P0#4：最后一条气泡 IsDone 后生成转 false，必须能在无后续事件时收尾（不死锁）。
/// </summary>
public class VoiceReplySpeechReaderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DoneBubble_ThenGeneratingFalse_EndsWithoutExtraEvent()
    {
        // 复现真实时序：reader 先跑并 TakeBaseline，气泡随后新建（OnItemsChanged 入 pending），
        // 写完 IsDone=true 后把 isGenerating 翻 false，此后不再有任何事件——P0#4 死锁场景
        ObservableCollection<ConversationItemBase> items = [];
        bool generating = true;
        List<string> chunks = [];

        Task reading = Task.Run(async () =>
        {
            VoiceReplySpeechReader reader = new(items, () => generating);
            await foreach (string chunk in reader.ReadAsync()) chunks.Add(chunk);
        });
        await Task.Delay(50); // 让 reader 进入循环完成 baseline

        TextConversationItem bubble = new(false) { Message = "第一句话。", IsDone = true };
        items.Add(bubble); // 新建气泡 → OnItemsChanged → pending
        await Task.Delay(50);
        generating = false; // 生成结束且无后续事件

        await reading.WaitAsync(Timeout);
        Assert.Contains(chunks, c => c.Contains("第一句话"));
    }

    [Fact]
    public async Task MultipleBubbles_AreReadInOrder()
    {
        ObservableCollection<ConversationItemBase> items = [];
        bool generating = true;
        List<string> chunks = [];

        Task reading = Task.Run(async () =>
        {
            VoiceReplySpeechReader reader = new(items, () => generating);
            await foreach (string chunk in reader.ReadAsync()) chunks.Add(chunk);
        });
        await Task.Delay(50); // baseline

        items.Add(new TextConversationItem(false) { Message = "第一句。", IsDone = true });
        items.Add(new TextConversationItem(false) { Message = "第二句。", IsDone = true });
        await Task.Delay(50);
        generating = false;

        await reading.WaitAsync(Timeout);
        string all = string.Concat(chunks);
        Assert.Contains("第一句", all);
        Assert.Contains("第二句", all);
    }

    [Fact]
    public async Task Cancellation_StopsReading()
    {
        ObservableCollection<ConversationItemBase> items = [];
        using CancellationTokenSource cts = new();
        VoiceReplySpeechReader reader = new(items, () => true);
        List<string> chunks = [];

        Task reading = Task.Run(async () =>
        {
            try { await foreach (string c in reader.ReadAsync(cts.Token)) chunks.Add(c); }
            catch (OperationCanceledException) { }
        });
        await Task.Delay(50);
        cts.Cancel();
        await reading.WaitAsync(Timeout);
        Assert.Empty(chunks);
    }

    /// <summary>
    /// P0#2：读句基线在提交前（构造 reader 那一刻）就定下；提交之后才出现的本轮回复气泡仍要读到，
    /// 即使它在本轮读句真正开始之前就已经进了集合。
    /// </summary>
    [Fact]
    public async Task ReplyAppearsAfterBaseline_IsStillRead()
    {
        ObservableCollection<ConversationItemBase> items =
            [new TextConversationItem(true) { Message = "上一轮的问题", IsDone = true }];
        bool generating = true;
        VoiceReplySpeechReader reader = new(items, () => generating); // 提交前：快照基线

        // 提交之后本轮回复才出现（读句还没开始跑就已经入集合）
        items.Add(new TextConversationItem(false) { Message = "本轮回复。", IsDone = true });
        generating = false;

        List<string> chunks = [];
        await foreach (string chunk in reader.ReadAsync()) chunks.Add(chunk);

        Assert.Contains(chunks, c => c.Contains("本轮回复"));
    }
}
