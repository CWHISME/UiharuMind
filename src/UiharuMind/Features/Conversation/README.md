# 会话功能（Conversation）

一次对话的全部界面与状态。角色扮演与 agent 共用这一套，差异由角色档位控制显隐。

根目录只放两样东西：**宿主要托管的那个组件**（`ConversationView`）与**视图模型**（`ConversationViewModel`，
按概念拆成九个 partial 文件，入口表在类头）。其余按概念放在子目录：

| 目录 | 里面是什么 | 先读哪个 |
|---|---|---|
| `View/` | 会话区的三段视图（头部 / 消息流 / composer）与视图侧机器（视口、跟底、滚轮续窗、搜索跳转的滚动） | `ConversationStreamView.axaml.cs` |
| `Stream/` | 条目怎么产生、留多少、怎么跟历史对账 | `Stream/README.md`（含七条不变量） |
| `Composer/` | 输入区那一排控件的数据：附件盘、补全、插话队列、状态行、工具行文案 | `AttachmentTrayViewData.cs` |
| `Items/` | 条目类型与它们的卡片视图，以及条目上的编辑/删除/分叉/重试与流式配对 | `ThinkingItem.cs` / `ToolCallItem.cs` / `DiffLineView.cs` / `AgentContentFormatter.cs` / `HandoffItems.cs` |
| `Turn/` | 一轮怎么跑、会话信号、旁观别人的轮、唤醒与审批认领 | `ConversationTurnRunner.cs` |
| `Session/` | 会话装配、信号订阅、朗读、工作区 MCP 确认 | `ConversationSessionBinder.cs` |
| `Group/` | 群壳、群成员、离席、建群 | `GroupShellViewData.cs` |
| `SessionList/` | 左栏会话列表与跨会话搜索 | `SessionListModel.cs` |
| `SidePanels/` | 右栏各面板（能力、上下文、记忆、工作区、子代理索引…） | `ConversationCapabilityViewData.cs` |
| `Search/` | 会话内搜索（栏、命中、定位、跳转决策） | `ConversationSearchViewData.cs` |
| `Artifacts/` | 产物区 | `ArtifactsViewData.cs` |
| `Pages/` | 页面壳与每页的配置（会话区之外的部分） | `ConversationPageData.cs` |
| `Single/`、`QuickChat/` | 单聊专用窗口、快捷对话窗口 | — |

## 三条容易踩的线

- **条目集合只有一个写入口**（`Stream/ConversationItemSink`）。绕过它直接 `Items.Add` 会丢掉判重，
  同一句话画两遍；`App.Tests/Architecture/ConversationItemWriteBoundaryTests` 会拦。
- **界面必须跟着历史末尾**。窗口、裁剪、对账都围绕这条（见 `Stream/README.md` 的 W1/W4）；
  破坏它的表现是「会话在跑，最新消息不显示」。
- **视图侧不持有状态**。三段视图只做控件层的事（滚动、键位、粘贴），值都挂在视图模型上；
  跨三段的逻辑（拖放、Ctrl+F）留在 `ConversationView` 外壳。
- **输入区自己只拥有四样东西**：文本与光标、补全面板、附件盘、插话队列。模式 / 权限档 / 扩展询问 /
  发送身份 / 纯文本都是**会话或全局设置**，输入区只是它们的编辑器——`ConversationViewModel.Composer.cs`
  管的是「这一排开关怎么改这些设置」，不是「输入区的状态」。把它们抽成 `ComposerViewModel`
  等于搬走别人的状态：正文卡片要读 `IsPlaintext`、装配要读 `PermissionModeIndex`、
  会话头与信号要刷 `Tray`，抽出去就得原样转发回来。

## 卡顿时先看这里（探针）

`UIHARU_STARTUP_PROBE=1` 起，点击停止到界面松手这一条线会在日志里留下六个数
（`Log.Debug`，阈值 5ms，低于它的段不报）：

| 打点名 | 量的是什么 | 线程 |
|---|---|---|
| `conversation/stop:ui` | 点击这一帧整段（读状态 + 派发 + 群停 + 撤插话） | UI |
| `conversation/stop:group` | 群调度器停当前发言人与后排 | UI |
| `conversation/stop:interjections` | 撤掉待发插话 | UI |
| `conversation/stop:cancel` | `Cancel()` 同步跑完所有回调（HTTP 断流、MCP 收尾…） | 线程池 |
| `conversation/stop:approvals` | 收掉待决审批卡 | UI（Post 回来） |
| `conversation/stop:click-to-idle` | 点击到会话真的转空闲（含轮末收尾） | 跨线程 |
| `conversation/reconcile:<reason>` | 轮末/空闲那一次尾部对账 | UI |

哪一个数字大，就去看那一段；`click-to-idle` 大而 `cancel` 小，说明钱花在轮末收尾上，
而不是取消本身。
