# 会话流：窗口、渲染与对账

会话流**没有虚拟化**，所以「界面上留多少条目、留的是历史哪一段」不是排版细节，而是内存与
正确性的源头。这个目录就是管这件事的地方。

## 概念 → 文件

| 概念 | 文件 |
|---|---|
| 视图侧的唯一入口（开窗 / 裁剪 / 对账都从这里进） | `ConversationStreamCoordinator.cs` |
| 窗口的下标运算（唯一能改起点/终点的地方） | `Core/AI/Chat/HistoryWindow.cs` |
| 开窗与裁剪的入口（跟着末尾） | `ConversationHistoryPager.cs` |
| 开窗与裁剪的入口（脱离末尾） | `ConversationHistoryPager.Detach.cs` |
| 裁剪策略：上限、锚点、待决审批边界 | `ConversationItemWindowTrimmer.cs` |
| 对账的判定与执行 | `ConversationHistoryReconciler.cs` |
| 对账的判据（顺序 / 尾部漏画） | `ConversationOrderCheck.cs` |
| 历史 → 条目（装配） | `ConversationHistoryRenderer.Build.cs` |
| 落盘那一段怎么补画（三档） | `ConversationHistoryRenderer.Persisted.cs` |
| 历史 → 集合的入口（回放/续窗/替换） | `ConversationHistoryRenderer.cs` |
| 条目集合的唯一写入口与判重 | `ConversationItemSink.cs` |
| 流式条目 ↔ 历史配对 | `../Items/ConversationItemActions.Pairing.cs` |
| 条目身份 | `../Items/ConversationItemIdentity.cs`、`Core/AI/Chat/ChatMessageIdentity.cs` |
| 历史来源（执行者优先，回落会话本体） | `ConversationWindowHistory.cs` |
| 内容流 → 条目（实时） | `ConversationTranscript*.cs` |
| 条目算谁的（执行者 / 会话本体 / 群投递） | `ConversationMessageOrigin.cs` |

## 七条不变量（动这块之前先读）

- **W1** 跟着末尾时，`Items` == `history[Window.Start, count)`。条目不是「随便留一窗」，
  而是窗口那一段；破坏它的表现就是界面停在半途、最新消息不显示。
- **W2** 窗口终点只有在脱离末尾（搜索跳到旧消息）时才不等于历史末尾。
- **W3** 裁剪只动头部，且必须同一拍把 `Start` 挪到锚点消息的下标，否则「加载更早」取回错的一段。
- **W4** 对账只在「空闲且未脱离」时动手；重放必须画到末尾，上界是「别把整段历史实体化」。
- **W5** 写入只经 `ConversationItemSink`，判重只认身份（消息标识 + 内容块序号）。
- **W6** 轮内不许 `DiscardAll`：转录器还攥着正在写的流式条目。
- **W7** 「这一刻读不到历史」≠「没有历史」（`TakeHistory` / `HistoryWindow.Extend` 都守这条）。

## 出问题先看哪里

| 症状 | 先看 |
|---|---|
| 最新消息不显示、界面停在半途 | `ReplayBounded`（W1/W4） |
| 同一条消息画两遍 / 真消息被吞 | `ConversationItemSink` 的身份登记、`WireStreamed` 配对 |
| 点「加载更早」取回错的一段 | 裁剪锚点（W3），`IndexOfSame` / `FindMessageStartIndex` 的判据 |
| 切回长会话卡 | 裁剪上限（`AgentMaxItems` / `DefaultBackgroundMaxItems`）与裁剪时机 |
| 点停止卡 / 界面假死 | `ConversationViewModel.OnStopSending`；探针 `UIHARU_UI_STALL_PROBE=1` + `UIHARU_STARTUP_PROBE=1` |
