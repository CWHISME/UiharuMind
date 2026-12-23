﻿using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.Prompts;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.Browser;
using UiharuMind.Core.AI.Execution.Tools.WebTools;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.Configs;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.Tools.Scheduler;

namespace UiharuMind.Core.Tests.Agent;

/// <summary>
/// 钉死装配的三个不变量之一：<b>非智能体档零注入</b>。
/// 普通角色只渲染提示词：框架的每一项能力都必须关掉、HarnessInstructions 必须为空——
/// 任何一项漏关都会向它们的上下文里悄悄注入内容,
/// 而这种污染在实机上几乎不可见(模型行为变化无法归因)。
/// </summary>
public class PromptOnlyZeroInjectionTests
{
    [Fact]
    public void BuildPromptOnlyOptions_DisablesEveryFrameworkCapability()
    {
        CharacterData character = new() { CharacterId = "rp", IsAgent = false };
        ChatOptions chatOptions = new();

        HarnessAgentOptions options = AgentOptionsFactory.BuildPromptOnlyOptions(
            character, new StubHistoryProvider(), [], chatOptions);

        Assert.Equal(string.Empty, options.HarnessInstructions);
        Assert.True(options.DisableWebSearch);
        Assert.Null(options.FileAccessStore); //1.16:框架文件工具只随 FileAccessStore 出现
        Assert.True(options.DisableFileMemory);
        Assert.True(options.DisableTodoProvider);
        Assert.True(options.DisableAgentModeProvider);
        Assert.True(options.DisableAgentSkillsProvider);
        Assert.True(options.DisableToolAutoApproval);
        Assert.True(options.DisableOpenTelemetry);
        Assert.Null(options.ChatOptions!.Tools); //普通角色不装配任何工具
    }

    /// <summary>
    /// 压缩是「零注入」的唯一例外，且这个例外必须是显式给的：
    /// 它只做排除与工具结果折叠，不往上下文里添加内容，因此不违背零注入；
    /// 但没传策略时必须仍是关的，免得哪天框架给它加了默认行为就悄悄生效（ADR 0006）。
    /// </summary>
    [Fact]
    public void BuildPromptOnlyOptions_CompactionIsOptInOnly()
    {
        CharacterData character = new() { CharacterId = "rp", IsAgent = false };

        HarnessAgentOptions without = AgentOptionsFactory.BuildPromptOnlyOptions(
            character, new StubHistoryProvider(), [], new ChatOptions());
        Assert.True(without.DisableCompaction);
        Assert.Null(without.CompactionStrategy);

        CompactionStrategy strategy = HistoryCompaction.Create(() => 128_000, new TurnInputEstimate());
        HarnessAgentOptions with = AgentOptionsFactory.BuildPromptOnlyOptions(
            character, new StubHistoryProvider(), [], new ChatOptions(), strategy);
        Assert.False(with.DisableCompaction);
        Assert.Same(strategy, with.CompactionStrategy);
    }

    private sealed class StubHistoryProvider : ChatHistoryProvider
    {
        public override IReadOnlyList<string> StateKeys => [];

        protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
            InvokingContext context, CancellationToken cancellationToken = default)
        {
            return new ValueTask<IEnumerable<ChatMessage>>([]);
        }

        protected override ValueTask StoreChatHistoryAsync(
            InvokedContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }
    }
}

/// <summary>
/// 不变量之二：<b>历史只写我们自己的消息</b>。
/// 框架各 provider 注入的消息(todo 快照、mode 通知、记忆片段)带 _attribution 溯源标记,
/// 一旦写进历史就会逐轮累积并被回灌,历史文件以指数式膨胀。
/// </summary>
public class HistoryAttributionTests
{
    [Fact]
    public void OwnMessages_AreOwnedByUs()
    {
        Assert.True(SessionChatHistoryProvider.IsOwnedByUs(new ChatMessage(ChatRole.User, "hello")));
        Assert.True(SessionChatHistoryProvider.IsOwnedByUs(new ChatMessage(ChatRole.Assistant, "hi")));
    }

    [Fact]
    public void FrameworkInjectedMessages_AreFilteredOut()
    {
        ChatMessage injected = new(ChatRole.User, "todo snapshot")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ChatMessageAnnotations.Attribution] = "TodoProvider",
            },
        };

        Assert.False(SessionChatHistoryProvider.IsOwnedByUs(injected));
    }

    /// <summary>
    /// 重新生成把跑过一轮的原消息重新当输入送进来，而框架此刻已在它身上就地盖了 _attribution。
    /// 摘章是 <c>TurnDriver.RunAsync</c> 的开场动作——漏了就是「气泡还在、重开会话没了」，
    /// 见 bug 记录（首条点名调用重新生成之后从历史里消失）。
    /// </summary>
    [Fact]
    public void RerunInput_AfterAttributionStamp_IsOwnedAgain()
    {
        ChatMessage input = new(ChatRole.User, "# Skill: wayfinder\n...")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ChatMessageAnnotations.NamedSkill] = "wayfinder",
                [ChatMessageAnnotations.Attribution] = "ChatHistory",
            },
        };

        Assert.False(SessionChatHistoryProvider.IsOwnedByUs(input));

        ChatMessageAnnotations.ClearAttribution(input);

        Assert.True(SessionChatHistoryProvider.IsOwnedByUs(input));
        //摘的只是溯源章,呈现轴上的标记不能跟着丢——气泡要靠它折叠成用户敲的那一行
        Assert.True(input.AdditionalProperties!.ContainsKey(ChatMessageAnnotations.NamedSkill));
    }

    /// <summary>
    /// 知识库检索片段是「存而不供」：由 <c>StoreChatHistoryAsync</c> 直接写进历史，
    /// 供给时被滤掉，因此不该再从 RequestMessages 那条路进来一次。
    /// 漏了这道就是逐轮翻倍——与交接文档同一类隐患。
    /// </summary>
    [Fact]
    public void KnowledgeSnippets_AreNeverAppendedAgain()
    {
        ChatMessage snippets = new(ChatRole.Tool, "SourceName: doc\nSimilarity: 0.427\nContent: ...")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ChatMessageAnnotations.Knowledge] = true,
            },
        };

        Assert.True(ChatMessageAnnotations.IsKnowledge(snippets));
        Assert.False(SessionChatHistoryProvider.IsOwnedByUs(snippets));
        Assert.False(ChatMessageAnnotations.IsKnowledge(new ChatMessage(ChatRole.User, "hello")));
    }

    /// <summary>
    /// 派活方插话的来源标记不能进 <c>Attribution</c> 那条过滤：它是子会话历史的一部分，
    /// 要落盘、要供给模型（只是来源需要被认出来）。复用溯源键的话，
    /// 这条纠偏在消费它的那次调用结束时根本落不了盘，等于白插。
    /// </summary>
    [Fact]
    public void ParentInterjection_IsOwnedByUs()
    {
        ChatMessage injection = new(ChatRole.User, "【发信人】先别管性能，把正确性修对");
        Assert.False(ChatMessageAnnotations.IsParentInterjection(injection));

        ChatMessageAnnotations.MarkParentInterjection(injection);

        Assert.True(ChatMessageAnnotations.IsParentInterjection(injection));
        Assert.True(SessionChatHistoryProvider.IsOwnedByUs(injection));
        Assert.False(ChatMessageAnnotations.IsParentInterjection(new ChatMessage(ChatRole.User, "hello")));
    }

    /// <summary>
    /// 框架产出的消息不带 CreatedAt，落历史时必须补上——<c>ChatSession.LastTime</c> 读的正是它。
    /// 不补的话缺失会被当成"现在"，会话列表那一行时间每次刷新都跳成刚刚
    /// </summary>
    [Fact]
    public void AppendedMessages_GetATimestamp_WhenTheFrameworkLeftItBlank()
    {
        DateTimeOffset fallback = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        ChatSession session = new() { IsTransient = true };
        ChatMessage fromFramework = new(ChatRole.Assistant, "framework reply");
        Assert.Null(fromFramework.CreatedAt);

        SessionChatHistoryProvider.AppendOwned(session, [fromFramework], fallback);

        Assert.Equal(fallback, fromFramework.CreatedAt);
        Assert.Equal(fallback.LocalDateTime, session.LastTime);
    }

    [Fact]
    public void AppendedMessages_KeepATimestampTheyAlreadyHad()
    {
        DateTimeOffset stamped = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        ChatSession session = new() { IsTransient = true };
        ChatMessage own = new(ChatRole.User, "hello") { CreatedAt = stamped };

        SessionChatHistoryProvider.AppendOwned(session, [own], stamped.AddMinutes(9));

        Assert.Equal(stamped, own.CreatedAt);
    }

    /// <summary>
    /// 请求消息回落到<b>本轮开始</b>而非落盘时刻。
    /// 框架交给持久化的请求消息是重建的副本、丢了时间戳，而落盘发生在一轮跑完之后——
    /// 两者共用落盘时刻的话，长回复跑过一分钟就会让用户消息显示得比模型回复还晚。
    /// 回复反过来<b>一律按落盘时刻</b>：远端模型的 created 是开口时刻而非说完时刻。
    /// </summary>
    [Fact]
    public void RequestMessages_FallBackToTheTurnStart_NotTheStoreTime()
    {
        DateTimeOffset turnStart = new(2026, 1, 2, 10, 56, 0, TimeSpan.Zero);
        DateTimeOffset responseAt = turnStart.AddMinutes(2);
        DateTimeOffset storedAt = turnStart.AddMinutes(3);
        ChatSession session = new() { IsTransient = true };

        ChatMessage rebuiltUserMessage = new(ChatRole.User, "问题");
        ChatMessage reply = new(ChatRole.Assistant, "回答") { CreatedAt = responseAt };
        SessionChatHistoryProvider.AppendOwned(session, [rebuiltUserMessage], turnStart);
        SessionChatHistoryProvider.AppendOwned(session, [reply], storedAt, restamp: true);

        Assert.Equal(turnStart, rebuiltUserMessage.CreatedAt);
        Assert.Equal(storedAt, reply.CreatedAt); //远端开口时刻不沿用
        Assert.True(rebuiltUserMessage.CreatedAt < reply.CreatedAt);
    }

    /// <summary>
    /// 实测形状：远端 created（UTC 整秒）是开始生成那一刻，长思考的回复三分钟后才说完、才进群。
    /// 留着它，成员窗口里这条就排在它之后才进群的发言前面，而群里是反过来的顺序
    /// </summary>
    [Fact]
    public void AssistantResponses_IgnoreTheProviderClock_UseTheStoreTime()
    {
        DateTimeOffset serverSaid = new(2026, 9, 28, 6, 58, 52, TimeSpan.Zero);
        DateTimeOffset storedAt = new(2026, 9, 28, 15, 1, 51, TimeSpan.FromHours(8));
        ChatSession session = new() { IsTransient = true };
        ChatMessage reply = new(ChatRole.Assistant, "判决书") { CreatedAt = serverSaid };

        SessionChatHistoryProvider.AppendOwned(session, [reply], storedAt, restamp: true);

        Assert.Equal(storedAt, reply.CreatedAt);
    }

    /// <summary>
    /// 中途插话带着注入时刻，却排在它之前那次调用的回复后面落盘：
    /// 时间要夹到不早于上一条，窗口里才不倒流
    /// </summary>
    [Fact]
    public void AppendedMessages_NeverPrecedeTheLastOneInHistory()
    {
        DateTimeOffset replyStored = new(2026, 9, 28, 15, 3, 3, TimeSpan.FromHours(8));
        ChatSession session = new() { IsTransient = true };
        session.History.Add(new ChatMessage(ChatRole.Assistant, "上一次调用的回复") { CreatedAt = replyStored });
        ChatMessage interjection = new(ChatRole.User, "[白露]: 插话") { CreatedAt = replyStored.AddMinutes(-1) };

        SessionChatHistoryProvider.AppendOwned(session, [interjection], replyStored.AddMinutes(-2));

        Assert.Equal(replyStored, interjection.CreatedAt);
    }

    /// <summary>
    /// 缺时间戳的旧存档消息不能回落"现在":那会让同一条消息每次读到不同的时间
    /// </summary>
    [Fact]
    public void LastTime_ForAMessageWithoutATimestamp_FallsBackToTheSession_NotNow()
    {
        DateTimeOffset updated = DateTimeOffset.Now.AddDays(-5);
        ChatSession session = new() { IsTransient = true, UpdatedAt = updated };
        session.History.Add(new ChatMessage(ChatRole.Assistant, "no timestamp"));

        Assert.Equal(updated.LocalDateTime, session.LastTime);
    }
}

/// <summary>
/// 不变量之五：<b>整段系统提示由我们按固定顺序拼，人格在最前，不带第二个身份</b>。
/// 顺序是 基座(所有角色共用、系统锁定) → 角色人格 → 用户卡 → 对话模板 → 工具纪律与工作目录 → 工作区规矩(见 ADR 0005)。
/// 框架对 HarnessInstructions 只做一件事——拼在角色段<b>之前</b>，因此那一层必须留空；
/// 一旦有人把纪律段或框架默认塞回 HarnessInstructions，症状是小模型先读一大段英文工具纪律、
/// 角色人格被压在后面，实机极难归因。
/// </summary>
public class HarnessInstructionsCompositionTests
{
    private const string PersonaMarker = "I am the persona line";

    /// <summary>
    /// 基座层已清空（<see cref="AgentBasePrompts.Base"/> 为空串）：不再断言「基座在人格之前」。
    /// 这里只守与人格相关的段序——人格标题在人格正文之前
    /// </summary>
    [Fact]
    public void AgentInstructions_PutThePersonaBeforeTheToolDisciplines()
    {
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test");
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        Assert.Equal(string.Empty, options.HarnessInstructions); //框架分层弃用,整段自己拼
        int persona = instructions.IndexOf(PersonaMarker, StringComparison.Ordinal);
        // 「## 文件操作」段已在提示词精简中退役(7a2dec2d),工具纪律的定位改用父标题 # 工具
        int disciplines = instructions.IndexOf(AgentPromptHeadings.Tools, StringComparison.Ordinal);
        Assert.True(persona >= 0, "角色人格丢了");
        Assert.True(disciplines > persona, "工具纪律必须排在角色人格之后");
        Assert.DoesNotContain("helpful AI assistant", instructions); //身份只由角色说
    }

    /// <summary>
    /// 裸角色卡（正文不带一级标题）由装配层补上 <c># 角色</c>，排在工具纪律之前
    /// </summary>
    [Fact]
    public void AgentInstructions_BarePersonaGetsItsOwnTopLevelHeading()
    {
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test");
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        int heading = instructions.IndexOf(AgentPromptHeadings.Character, StringComparison.Ordinal);
        int persona = instructions.IndexOf(PersonaMarker, StringComparison.Ordinal);
        Assert.True(heading >= 0, $"裸角色卡缺 {AgentPromptHeadings.Character} 标题");
        Assert.True(persona > heading, "人格标题必须排在人格正文之前");
    }

    /// <summary>
    /// <c>##</c> 开头不算自带标题：它只是子节，代替不了父标题。不补的话整段按 markdown
    /// 结构读会挂到上一节（基座）名下——旧判据 <c>StartsWith('#')</c> 在这里漏补。
    /// </summary>
    [Fact]
    public void AgentInstructions_SubHeadingCardStillGetsParentTitle()
    {
        const string cardHead = "## 风格\n- 短句，先动手再说";
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test", persona: cardHead);
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        Assert.Contains(AgentPromptHeadings.Character, instructions);
        Assert.Contains(cardHead, instructions);
    }

    /// <summary>
    /// 手写锚点以 <c>##</c> 开头时同样补标题——子节代替不了父标题，否则它按 markdown
    /// 结构读会挂到「工作区规矩」名下，与角色卡侧同一口径。
    /// </summary>
    [Fact]
    public void PersonaAnchor_SubHeadingStillGetsParentTitle()
    {
        const string anchor = "## 语气\n短句，先动手再说。";
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test", out var segments,
            characterName: "晨曦", anchor: anchor);
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        AgentPromptSegment anchorSeg = Assert.Single(segments, x => x.Section == EPromptSection.PersonaAnchor);
        Assert.StartsWith(AgentPromptHeadings.PersonaAnchor, anchorSeg.Text);
        Assert.Contains(anchor, instructions);
    }

    /// <summary>
    /// 无名卡不发 coda：没名字钉什么身份。描述是 coda 进提示词的唯一入口，
    /// 它没出现即证明空段没入册。
    /// </summary>
    [Fact]
    public void PersonaCoda_Absent_WithoutCharacterName()
    {
        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test",
            characterDescription: "活泼、有冲劲").ChatOptions?.Instructions ?? string.Empty;

        Assert.DoesNotContain("活泼、有冲劲", instructions);
    }
    

    /// <summary>
    /// 技能模型可见性的全局总闸(ADR 0003 例外):关掉后框架 provider 不挂,
    /// 广告列表与框架的 load_skill 三个工具一起从模型侧消失,由自建同名 load_skill
    /// 顶上(仍能按名加载广告列表内的被动技能,见 AgentAssembler.BuildTools);默认开着,
    /// 点名调用不依赖这一路,关上后照常可用。
    /// </summary>
    [Fact]
    public void AgentSkillsProvider_RespectsGlobalModelSkillsSwitch()
    {
        // 默认:agent 档挂技能 provider
        HarnessAgentOptions enabled = BuildAgentOptions("/tmp/uiharu-agent-test");
        Assert.False(enabled.DisableAgentSkillsProvider);

        // 全局关闭:provider 不挂
        HarnessAgentOptions disabled = BuildAgentOptions("/tmp/uiharu-agent-test", disableSkillsProvider: true);
        Assert.True(disabled.DisableAgentSkillsProvider);
    }

    /// <summary>
    /// 全局技能开关进入装配快照:切换后必须重建,否则模型继续按旧装配(挂/不挂)
    /// 收发消息。与 <c>DisabledSkills</c> 同口径——都属装配输入。
    /// </summary>
    [Fact]
    public void ChangedModelSkillsEnabled_ProduceDifferentSnapshot()
    {
        CharacterData character = new() { CharacterId = "agent", IsAgent = true };

        AgentAssemblyFacts on = AgentAssemblyFacts.Capture(character,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, ModelSkillsEnabled = true,
            });
        AgentAssemblyFacts off = AgentAssemblyFacts.Capture(character,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, ModelSkillsEnabled = false,
            });

        Assert.NotEqual(on, off); //开关切换 → 下一次挂接重建装配
    }

    /// <summary>
    /// 工具纪律段挂在自己的 <c># 工具</c> 父标题之下。
    ///
    /// 这不是排版洁癖：角色段（人格）以一级标题起头（<c># 角色</c> 或卡自带标题），
    /// 工具纪律若像从前那样直接从 <c>## 工作目录</c> 开始，
    /// 按 markdown 结构读就整个成了「角色段」的子节——层级说了一件与事实不符的事。
    /// </summary>
    [Fact]
    public void ToolDisciplines_LiveUnderTheirOwnTopLevelHeading()
    {
        // 文件操作段已退役(7a2dec2d)。现在活着的是工作目录/草稿目录/记忆/Python/知识库——
        // 用一份各能力都开满的配置让它们全部出现,父标题的层级才验得到
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test",
            new AgentToolConfig { EnableFileAccess = true, EnableShellExecution = true, EnableKnowledgeSearchTool = true },
            pythonInterpreter: "/tmp/uiharu-python-test/bin/python",
            outputRoom: "/tmp/uiharu-room-test/ws/12345678",
            memoryDirectory: "/tmp/uiharu-data/Agent/Workspaces/ws/Memory");
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        int tools = instructions.IndexOf(AgentPromptHeadings.Tools, StringComparison.Ordinal);
        Assert.True(tools >= 0, "工具纪律段缺少父标题");
        //每个二级段都在父标题之后,没有一个跑到外面去
        foreach (string section in new[]
                 {
                     AgentPromptHeadings.Directories("##"), AgentPromptHeadings.Python, AgentPromptHeadings.KnowledgeBase,
                 })
        {
            int at = instructions.IndexOf(section, StringComparison.Ordinal);
            Assert.True(at > tools, $"{section} 跑到了 {AgentPromptHeadings.Tools} 之外");
        }
    }

    /// <summary>
    /// 一项工具纪律都没有时整段不出现：只挂一个空的父标题是纯噪声
    /// </summary>
    [Fact]
    public void ToolDisciplines_AreOmittedEntirely_WhenNothingIsMounted()
    {
        AgentToolConfig nothing = new()
        {
            EnableFileAccess = false,
            EnableVisionTool = false,
            EnableKnowledgeSearchTool = false,
            EnableSubAgent = false,
            // 这一项从前漏在这里:它默认为 true,于是这份"什么都没挂"的配置其实挂着 shell。
            // 从前看不出来是因为 shell 没有纪律段——它是唯一挂了工具却零指示的能力
            EnableShellExecution = false,
            // 同一个坑的第二次:联网也默认为 true,而它从前同样没有纪律段
            // (主代理挂了 WebSearch/WebFetch 却零指示)。段落清单两档共用之后它有了,
            // 于是这份"什么都没挂"的配置又变成挂着联网
            EnableWebSearch = false,
        };

        HarnessAgentOptions options = BuildAgentOptions(string.Empty, nothing);

        Assert.DoesNotContain(AgentPromptHeadings.Tools, options.ChatOptions?.Instructions ?? string.Empty);
    }

    /// <summary>
    /// 受管 Python 环境的纪律段<b>只在环境真的就绪时出现</b>，且排在工作目录段之后。
    ///
    /// 两条都是承重的：Python 不是一个工具，是 <c>Shell</c> 的一个分项（见 ADR 0019）。
    /// 命令行纪律段已退役（有效内容并进基座），Python 段独立存在。
    /// </summary>
    /// 环境没建就把解释器路径写进提示词，模型会照着调然后白烧一次调用——
    /// 与 ADR 0017「判据取装配结果而非配置意图」是同一条道理。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PythonDiscipline_AppearsOnlyWhenEnvironmentIsReady(bool ready)
    {
        AgentToolConfig config = new() { EnableShellExecution = true, EnableFileAccess = true };
        string interpreter = ready ? "/tmp/uiharu-python-test/bin/python" : string.Empty;

        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test", config,
            pythonInterpreter: interpreter);
        string instructions = options.ChatOptions?.Instructions ?? string.Empty;

        if (!ready)
        {
            Assert.DoesNotContain(AgentPromptHeadings.Python, instructions);
            return;
        }

        Assert.Contains(AgentPromptHeadings.Python, instructions);
        // 反过来钉:解释器的绝对路径<b>不许</b>出现。环境由 PATH 前置激活,写进提示词就等于
        // 要求模型每次给一个含空格的长路径加引号(见 ADR 0019)
        Assert.DoesNotContain(interpreter, instructions);
        Assert.Contains(".py", instructions);
        Assert.True(
            instructions.IndexOf(AgentPromptHeadings.Python, StringComparison.Ordinal) >
            instructions.IndexOf(AgentPromptHeadings.Directories("##"), StringComparison.Ordinal),
            "Python 段必须排在目录段之后——路径事实在前");
    }

    /// <summary>
    /// 没挂 shell 就<b>绝不</b>发 Python 段：没有任何工具跑得动那个解释器，
    /// 说了纯属噪声，还会诱导模型去找一个不存在的执行途径。
    /// </summary>
    [Fact]
    public void PythonDiscipline_NeverAppearsWithoutShell()
    {
        AgentToolConfig config = new() { EnableShellExecution = false, EnableFileAccess = true };

        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test", config,
            pythonInterpreter: "/tmp/uiharu-python-test/bin/python");

        Assert.DoesNotContain(AgentPromptHeadings.Python,
            options.ChatOptions?.Instructions ?? string.Empty);
    }

    /// <summary>无房间（无会话）时草稿那一条不出现：指一个不存在的目录比不说更糟</summary>
    [Fact]
    public void OutputRoom_IsAbsent_WhenNoRoom()
    {
        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test")
            .ChatOptions?.Instructions ?? string.Empty;

        Assert.DoesNotContain("$DRAFT", instructions);
    }

    /// <summary>
    /// Python 段只讲环境与跑法，不再复述房间与引用格式（那是通用草稿段的事）——
    /// 同一个路径与同一套格式每轮印两遍是纯粹的固定开销。
    /// 去重的本质：旧复述句消失，房间路径一次都不出现。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PythonDiscipline_DoesNotRepeatTheRoom(bool roomKnown)
    {
        AgentToolConfig config = new() { EnableShellExecution = true, EnableFileAccess = true };
        const string room = "/tmp/uiharu-room-test/ws/12345678";

        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test", config,
            pythonInterpreter: "/tmp/uiharu-python-test/bin/python",
            outputRoom: roomKnown ? room : string.Empty)
            .ChatOptions?.Instructions ?? string.Empty;

        Assert.Contains(AgentPromptHeadings.Python, instructions);
        Assert.Contains(".py", instructions);
        Assert.DoesNotContain("写到这个目录", instructions);
        Assert.DoesNotContain(room, instructions);
    }

    /// <summary>角色禁掉的扩展不进名单，全禁且没有 MCP 时整段不出</summary>
    [Fact]
    public void ExtensionsSection_LeavesOutDisabledOnes()
    {
        AgentToolConfig partly = new() { DisabledExtensions = { "browser", "image", "audio" } };
        BuildAgentOptions("/tmp/uiharu-agent-test", out IReadOnlyList<AgentPromptSegment> segments, partly);
        string roster = Assert.Single(segments, x => x.Section == EPromptSection.Extensions).Text;
        Assert.Contains("- desktop", roster);
        Assert.DoesNotContain("- browser", roster);

        AgentToolConfig all = new() { DisabledExtensions = [..BuiltinExtensions.Names] };
        BuildAgentOptions("/tmp/uiharu-agent-test", out segments, all);
        Assert.DoesNotContain(segments, x => x.Section == EPromptSection.Extensions);
    }

    /// <summary>无记忆目录(回退档或无工作区上下文)时记忆段不出现</summary>
    [Fact]
    public void MemorySection_IsAbsent_WithoutMemoryDirectory()
    {
        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test")
            .ChatOptions?.Instructions ?? string.Empty;

        Assert.DoesNotContain("$MEMORY", instructions);
    }

    /// <summary>记忆段只指名真实在场的能力：shell 关掉时不提"删记忆走 Shell"</summary>
    [Fact]
    public void MemorySection_OmitsShellHint_WhenShellIsMountedOff()
    {
        AgentToolConfig config = new() { EnableShellExecution = false };
        const string memory = "/tmp/uiharu-data/Agent/Workspaces/ws/Memory";

        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test", config, memoryDirectory: memory)
            .ChatOptions?.Instructions ?? string.Empty;

        Assert.Contains("记忆目录 $MEMORY", instructions);
        Assert.DoesNotContain("删记忆文件走", instructions);
    }

    /// <summary>产出目录:本套测试不碰真实 AppPaths,只要是个合法绝对路径就够</summary>
    private static readonly string PythonOutputDirectory =
        Path.Combine(Path.GetTempPath(), "uiharu-agent-outputs-test");

    private static HarnessAgentOptions BuildAgentOptions(string workingDirectory,
        AgentToolConfig? tools = null, string workspaceInstructions = "", McpToolSet? mcp = null,
        string pythonInterpreter = "", string outputRoom = "", string memoryDirectory = "",
        bool disableSkillsProvider = false, string characterName = "", string characterDescription = "",
        string? persona = null, string? anchor = null)
    {
        return BuildAgentOptions(workingDirectory, out _, tools, workspaceInstructions, mcp,
            pythonInterpreter, outputRoom, memoryDirectory, disableSkillsProvider,
            characterName, characterDescription, persona, anchor);
    }

    private static HarnessAgentOptions BuildAgentOptions(string workingDirectory,
        out IReadOnlyList<AgentPromptSegment> segments, AgentToolConfig? tools = null,
        string workspaceInstructions = "", McpToolSet? mcp = null, string pythonInterpreter = "",
        string outputRoom = "", string memoryDirectory = "", bool disableSkillsProvider = false,
        string characterName = "", string characterDescription = "", string? persona = null,
        string? anchor = null)
    {
        CharacterData character = new()
        {
            CharacterId = "agent", IsAgent = true, Tools = tools ?? new AgentToolConfig(),
            CharacterName = characterName, Description = characterDescription,
        };
        if (anchor != null) character.PersonaAnchor = anchor;
        string skillsDir = Path.Combine(Path.GetTempPath(), "uiharu-skills-test");
        Directory.CreateDirectory(skillsDir);

        // 角色段由调用方先填好(实机里是 CharacterPromptBuilder 的产物)
        ChatOptions chatOptions = new() { Instructions = persona ?? PersonaMarker };

        // 装配计划取代原先那 14 个位置参数:每一项写着自己的名字,加字段也不必改所有调用点
        AgentAssemblyPlan plan = new()
        {
            Profile = new AgentBuildProfile
            {
                Character = character,
                PermissionMode = EAgentPermissionMode.AutoEdit,
            },
            WorkingDirectory = workingDirectory,
            WorkspaceInstructions = workspaceInstructions,
            SkillsSource = new AgentFileSkillsSource(skillsDir),
            DisableSkillsProvider = disableSkillsProvider,
            Mcp = mcp ?? McpToolSet.Empty,
            PythonInterpreterPath = pythonInterpreter,
            PythonOutputDirectory = pythonInterpreter.Length > 0 ? PythonOutputDirectory : string.Empty,
            OutputRoomDirectory = outputRoom,
            MemoryDirectory = memoryDirectory,
        };

        // shell 路径固定给一个假值:本套测试只校验拼接与顺序,真解析出来的 shell 因机而异
        return AgentOptionsFactory.BuildAgentOptions(plan, new StubHistoryProvider(), [], chatOptions,
            "/bin/bash", out segments);
    }

    /// <summary>
    /// 主代理指令里凡反引号包裹的内容必须以已知工具名开头（允许写成完整调用，如 <c>Read $MEMORY</c>）。
    /// 子代理侧能按真实装配的工具集反向校验(见
    /// <c>SubAgentBoundaryTests.SubAgentInstructions_OnlyNameToolsThatExist</c>);
    /// 主代理侧装配真工具集要 chat client,所以退而求其次用「全量已知工具名」做反向校验——
    /// 不在集合里的反引号内容(python、[sub-session: …] 这类历史违例)直接失败。
    /// 集合刻意不写字面量:全部取各 Tool 的 ToolName 常量,新增工具时漏加会在这里暴露。
    /// </summary>
    [Fact]
    public void MainAgentInstructions_BacktickNamesMustBeKnownTools()
    {
        // 提示词精简后默认装配只剩工作目录段,没有任何反引号——这条不变量会空转。
        // 用开满的配置拼出记忆/Python/知识库段,让反引号工具名重新出现,校验才有对象
        string instructions = BuildAgentOptions("/tmp/uiharu-agent-test",
                new AgentToolConfig { EnableFileAccess = true, EnableShellExecution = true, EnableKnowledgeSearchTool = true },
                pythonInterpreter: "/tmp/uiharu-python-test/bin/python",
                memoryDirectory: "/tmp/uiharu-data/Agent/Workspaces/ws/Memory")
            .ChatOptions?.Instructions ?? string.Empty;

        HashSet<string> known = new(StringComparer.Ordinal)
        {
            FileToolNames.Read, FileToolNames.Write, FileToolNames.Edit, FileToolNames.Glob,
            FileToolNames.Grep, CharacterRunnerFactory.ShellToolName,
            WebSearchTool.ToolName, WebFetchTool.ToolName, VisionTool.ToolName, KnowledgeTool.ToolName,
            SchedulerTools.ToolName, ExtensionCalls.HelpName, ExtensionCalls.CallName,
            SubAgentTool.ToolName, SubAgentTool.MessageToolName,
        };

        MatchCollection mentioned = Regex.Matches(instructions, "`([^`]+)`");
        Assert.NotEmpty(mentioned); //反引号写法本身也要在,否则这条不变量会空转
        foreach (Match match in mentioned)
        {
            string tool = match.Groups[1].Value.Split(' ')[0];
            Assert.True(known.Contains(tool),
                $"主代理指令里反引号内容 `{match.Groups[1].Value}` 不以已知工具名开头");
        }
    }

    /// <summary>
    /// 主代理不撞框架默认的 40 次工具往返上限:撞上后长轮后半段的剩余调用不再自动执行,
    /// 而是转成审批请求弹卡(实测 66 个工具调用即触发)。两个上限都显式设大≈去掉数量限制,
    /// 同时保留失控兜底(主代理也跑无人值守定时任务,不能真设无限)。
    /// </summary>
    [Fact]
    public void MainAgent_IterationCaps_AreRaisedAboveFrameworkDefaults()
    {
        HarnessAgentOptions options = BuildAgentOptions("/tmp/uiharu-agent-test");

        Assert.Equal(AgentOptionsFactory.MaxIterationsPerRequest, options.MaximumIterationsPerRequest);
        Assert.NotNull(options.ToolApprovalAgentOptions);
        Assert.Equal(AgentOptionsFactory.MaxIterationsPerRequest,
            options.ToolApprovalAgentOptions!.MaxAutoApprovalIterations);
    }

    private sealed class StubHistoryProvider : ChatHistoryProvider
    {
        public override IReadOnlyList<string> StateKeys => [];

        protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
            InvokingContext context, CancellationToken cancellationToken = default)
        {
            return new ValueTask<IEnumerable<ChatMessage>>([]);
        }

        protected override ValueTask StoreChatHistoryAsync(
            InvokedContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }
    }
}

/// <summary>
/// 不变量之四：<b>子代理不越权、不递归</b>。
///
/// 子代理现在跑<b>它自己的</b> <c>TurnDriver</c>（一次委派就是一个子会话），
/// 审批请求冒到派活者这一轮的回应口，所以「非完全自动档必须只读」那条硬裁剪已经解除：
/// 挂什么由能力配置定，能不能动手由 <see cref="ApprovalModeMapper"/> 定，
/// 与主代理完全同一口径（见 ADR 0021）。
///
/// 仍然钉死的两条：<b>委派的四档工具集一致、边界只由权限档回答</b>（档位只是分工，ADR 0112 修订；
/// 曾经探索档恒定只读——那条产品决定已取消），以及<b>工具集绝不含子代理工具自身</b>（无限递归）。
/// </summary>
public class SubAgentBoundaryTests
{
    private const string TestWorkingDirectory = "/tmp/uiharu-subagent-test";

    private static SubAgentAssembly.SubAgentAssemblyInput NewInput(
        AgentToolConfig? config = null,
        EAgentPermissionMode mode = EAgentPermissionMode.AutoEdit,
        string workspaceInstructions = "")
    {
        return new SubAgentAssembly.SubAgentAssemblyInput
        {
            Config = config ?? new AgentToolConfig(),
            WorkingDirectory = TestWorkingDirectory,
            PermissionMode = mode,
            WorkspaceInstructions = workspaceInstructions,
        };
    }

    private static List<string> ToolNamesOf(HarnessAgentOptions? options)
    {
        Assert.NotNull(options);
        return options!.ChatOptions!.Tools!.OfType<AIFunction>().Select(x => x.Name).ToList();
    }

    private static IList<AITool> ToolsOf(HarnessAgentOptions? options)
    {
        Assert.NotNull(options);
        return options!.ChatOptions!.Tools!;
    }

    /// <summary>
    /// 子代理的采样参数跟着输入走:输入给了就进 ChatOptions,不给就保持旧行为(空)。
    /// 从前 <c>BuildSubAgentOptions</c> 里是裸 <c>new ChatOptions</c>,卡上的 temperature
    /// 改了也到不了子代理——主代理那条路(Assemble 62 行)一直是对的,只有这条漏了。
    /// </summary>
    [Fact]
    public void SubAgentOptions_CarrySamplingParams_FromInput()
    {
        SubAgentAssembly.SubAgentAssemblyInput input = NewInput() with
        {
            Sampling = new ChatPromptExecutionSettings
            {
                OmitSamplingParams = false, Temperature = 0.7, TopP = 0.8,
            },
        };

        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(input);

        Assert.NotNull(options);
        Assert.Equal(0.7f, options!.ChatOptions!.Temperature);
        Assert.Equal(0.8f, options.ChatOptions.TopP);
    }

    /// <summary>输入没给采样时保持旧行为:ChatOptions 里不带采样参数,不替调用方编值</summary>
    [Fact]
    public void SubAgentOptions_OmitSampling_WhenInputHasNone()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(NewInput());

        Assert.NotNull(options);
        Assert.Null(options!.ChatOptions!.Temperature);
        Assert.Null(options.ChatOptions.TopP);
    }

    /// <summary>
    /// 脑恒定只读，<b>与档位无关</b>。这是产品决定不是技术限制：
    /// 一次"帮我看看"不该顺手改掉东西。
    /// </summary>
    [Theory]
    [InlineData(EAgentPermissionMode.ReadOnly)]
    [InlineData(EAgentPermissionMode.AutoEdit)]
    [InlineData(EAgentPermissionMode.FullAuto)]
    public void SubAgentTools_AreReadOnly_ForBrain(EAgentPermissionMode mode)
    {
        List<string> names = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with { SubAgentProfile = SubAgentProfile.Brain }));

        // 脑的技能面钉死：Grep/Read 之外不挂 Glob（内容向，目录形状不关心）、不挂写工具、不挂联网
        Assert.Contains(FileToolNames.Read, names);
        Assert.DoesNotContain(FileToolNames.Glob, names);
        Assert.Contains(FileToolNames.Grep, names);
        Assert.DoesNotContain(WebSearchTool.ToolName, names);
        Assert.DoesNotContain(WebFetchTool.ToolName, names);
        // 脑不主动开口：没有给主代理发消息的那把 SendMessage（ADR 0082）
        Assert.DoesNotContain(ParentMessageTool.ToolName, names);
        // 名单取自工具侧的那一份,不在测试里重抄一遍:漏抄一个新增的写工具,
        // 这条不变量就会在不报错的情况下失效
        string[] mutating = [..FileToolNames.Mutating, CharacterRunnerFactory.ShellToolName];
        Assert.DoesNotContain(names, name => mutating.Contains(name));
    }

    /// <summary>
    /// 扩展（生图、浏览器、音频与 MCP）随主代理那一侧给子代理；脑恒定只读、不挂扩展（ADR 0079）
    /// </summary>
    [Fact]
    public void SubAgentTools_IncludeExtensions_ButNotForBrain()
    {
        SubAgentAssembly.SubAgentAssemblyInput input = NewInput() with { Browser = PuppeteerBrowserHost.Shared };

        Assert.Contains(ExtensionCalls.CallName, ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(input)));
        Assert.DoesNotContain(ExtensionCalls.CallName, ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            input with { SubAgentProfile = SubAgentProfile.Brain })));
    }

    /// <summary>
    /// 委派的四档（通用 / 探索 / 评审 / 设计）<b>挂同一份工具集</b>（ADR 0112 修订）。
    /// 这条替代了从前那条「探索档恒定只读」——那条产品决定已取消：挂什么只由能力配置与场合表决定，
    /// 能不能真的动手由审批档回答（主代理同口径，见 <see cref="ApprovalModeMapper"/>）。
    /// </summary>
    [Theory]
    [InlineData(EAgentPermissionMode.ReadOnly)]
    [InlineData(EAgentPermissionMode.AutoEdit)]
    [InlineData(EAgentPermissionMode.FullAuto)]
    public void DelegationTiers_MountTheSameTools(EAgentPermissionMode mode)
    {
        string[] general = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with { ShellTool = StubShellTool() })).ToArray();
        string[] explorer = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with { ShellTool = StubShellTool(), SubAgentProfile = SubAgentProfile.Explorer })).ToArray();
        string[] reviewer = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with { ShellTool = StubShellTool(), SubAgentProfile = SubAgentProfile.Reviewer })).ToArray();
        string[] designer = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with { ShellTool = StubShellTool(), SubAgentProfile = SubAgentProfile.Designer })).ToArray();

        Assert.Equal(general, explorer);
        Assert.Equal(general, reviewer);
        Assert.Equal(general, designer);

        // 同一档跨权限档也一模一样：工具集只由场合表与能力配置决定，权限档只进审批规则
        Assert.Equal(ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: EAgentPermissionMode.ReadOnly) with { ShellTool = StubShellTool() })), general);

        // 四档都挂 Glob、联网、shell（脑才是那个连 Glob 都没有的内容向档，见 ADR 0082）
        Assert.Contains(FileToolNames.Glob, general);
        Assert.Contains(WebSearchTool.ToolName, general);
        Assert.Contains(CharacterRunnerFactory.ShellToolName, general);
    }

    /// <summary>委派的四档都能联系主代理（异步协作通道，能续跑能反问）；脑没有</summary>
    [Theory]
    [InlineData(ESubAgentType.General)]
    [InlineData(ESubAgentType.Explorer)]
    [InlineData(ESubAgentType.Reviewer)]
    [InlineData(ESubAgentType.Designer)]
    public void DelegationTiersGetParentMessage_ButBrainDoesNot(ESubAgentType type)
    {
        List<string> readOnly = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Of(type) }));
        Assert.Contains(ParentMessageTool.ToolName, readOnly);

        List<string> brain = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Brain }));
        Assert.DoesNotContain(ParentMessageTool.ToolName, brain);
    }

    /// <summary>探索档是开放活：轮次上限沿用委派上限，不压脑的有界值（<see cref="BrainTool.MaxIterations"/>）</summary>
    [Fact]
    public void Explorer_HasDelegationIterationCap()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Explorer });

        Assert.NotNull(options);
        Assert.Equal(SubAgentTool.MaxIterations, options!.MaximumIterationsPerRequest);
    }

    /// <summary>
    /// 子代理不撞框架默认的 40 次<b>自动放行</b>上限：撞上后长轮后半段剩余调用不再自动执行、
    /// 而是转成审批请求弹卡（主代理已有同口径测试，见 <c>MainAgent_IterationCaps_AreRaisedAboveFrameworkDefaults</c>）。
    /// 两个上限同源同值，现实任务不可能撞上，又保留失控兜底
    /// </summary>
    [Fact]
    public void SubAgentOptions_IterationCaps_AreRaisedAboveFrameworkDefaults()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(NewInput());

        Assert.NotNull(options);
        Assert.Equal(SubAgentTool.MaxIterations, options!.MaximumIterationsPerRequest);
        Assert.NotNull(options.ToolApprovalAgentOptions);
        Assert.Equal(SubAgentTool.MaxIterations, options.ToolApprovalAgentOptions!.MaxAutoApprovalIterations);
    }

    /// <summary>脑是有界活：两个迭代上限都与 <see cref="BrainTool.MaxIterations"/> 同值，不落框架默认的 40</summary>
    [Fact]
    public void BrainOptions_IterationCaps_MatchBrainLimit()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Brain });

        Assert.NotNull(options);
        Assert.Equal(BrainTool.MaxIterations, options!.MaximumIterationsPerRequest);
        Assert.NotNull(options.ToolApprovalAgentOptions);
        Assert.Equal(BrainTool.MaxIterations, options.ToolApprovalAgentOptions!.MaxAutoApprovalIterations);
    }

    /// <summary>
    /// 档位的差别落在<b>产出纪律</b>上：评审与设计各发自己的那一段、探索与通用都没有，
    /// 且都不该混进别档的纪律。工具面既然相同，提示词里就只剩这一处不同。
    /// </summary>
    [Theory]
    [InlineData(ESubAgentType.Reviewer, SubAgentPrompts.ReviewDiscipline)]
    [InlineData(ESubAgentType.Designer, SubAgentPrompts.DesignDiscipline)]
    [InlineData(ESubAgentType.Explorer, null)]
    [InlineData(ESubAgentType.General, null)]
    public void TierDiscipline_ComesFromTheTier_NotFromTools(ESubAgentType type, string? expectedDiscipline)
    {
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput() with { SubAgentProfile = SubAgentProfile.Of(type) })!
            .ChatOptions!.Instructions!;

        Assert.Contains(AgentPromptHeadings.Tools, instructions);
        foreach (string discipline in new[]
                 {
                     SubAgentPrompts.BrainDiscipline, SubAgentPrompts.ReviewDiscipline, SubAgentPrompts.DesignDiscipline,
                 })
        {
            Assert.Equal(expectedDiscipline == discipline, instructions.Contains(discipline));
        }
    }

    /// <summary>
    /// 场合表允许子代理用的每一档，开着、资源备齐时子代理都真的挂上了；不允许的一档也不多挂。
    /// 从前子代理另写一份工具名单，主代理新加的能力（浏览器、配音、转写）都漏了它，没有任何地方报错——
    /// 现在名单只有场合表一份，这条盯的是「表里允许了，子代理那边却没把资源备齐」
    /// </summary>
    [Fact]
    public void SubAgentTools_FollowTheScopeTable()
    {
        Dictionary<EAgentCapability, string> representative = new()
        {
            [EAgentCapability.FileAccess] = FileToolNames.Read,
            [EAgentCapability.Shell] = CharacterRunnerFactory.ShellToolName,
            [EAgentCapability.WebSearch] = WebSearchTool.ToolName,
            [EAgentCapability.VisionTool] = VisionTool.ToolName,
            [EAgentCapability.Extensions] = ExtensionCalls.CallName,
            [EAgentCapability.KnowledgeSearch] = KnowledgeTool.ToolName,
            [EAgentCapability.ScheduledTasks] = SchedulerTools.ToolName,
            [EAgentCapability.ParentMessage] = ParentMessageTool.ToolName,
        };
        AgentToolConfig everything = new()
        {
            EnableSpeak = true, EnableKnowledgeSearchTool = true, EnableScheduledTasks = true,
        };
        List<string> names = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(everything, EAgentPermissionMode.FullAuto) with
            {
                ShellTool = StubShellTool(),
                ImageModelsConfigured = true,
                SessionId = "sub-session",
                Browser = PuppeteerBrowserHost.Shared,
                Character = new CharacterData { CharacterName = "Sub" },
            }));

        AgentToolScopeRule rule = AgentToolScopes.Of(EAgentToolScope.SubAgent);
        foreach ((EAgentCapability capability, string toolName) in representative)
        {
            if (rule.Allows(capability)) Assert.Contains(toolName, names);
            else Assert.DoesNotContain(toolName, names);
        }

        // 表里新允许了一档却没给代表工具名，上面这段就会悄悄漏验它
        Assert.All(rule.Allowed, capability => Assert.True(representative.ContainsKey(capability),
            $"场合表允许子代理用 {capability}，但这条测试没有它的代表工具名"));
    }

    /// <summary>
    /// 通用档在<b>每一个</b>权限档下都挂写工具——能不能真的动手交给
    /// <see cref="ApprovalModeMapper"/>，与主代理同一口径。
    /// 这条从前是反的（非完全自动档削成只读），改动理由见 ADR 0021。
    /// </summary>
    [Theory]
    [InlineData(EAgentPermissionMode.ReadOnly)]
    [InlineData(EAgentPermissionMode.AutoEdit)]
    [InlineData(EAgentPermissionMode.FullAuto)]
    public void SubAgentTools_IncludeWriteTools_ForGeneral(EAgentPermissionMode mode)
    {
        List<string> names = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(NewInput(mode: mode)));

        Assert.Contains(FileToolNames.Write, names);
        Assert.Contains(FileToolNames.Edit, names);
    }

    /// <summary>
    /// 审批规则必须与主代理同源：档位语义只能有一处定义（<see cref="ApprovalModeMapper"/>），
    /// 否则「完全自动」在主代理与子代理身上会渐渐变成两个意思。
    /// </summary>
    [Fact]
    public void SubAgent_ApprovalRules_ComeFromTheSameMapper()
    {
        HarnessAgentOptions? options =
            SubAgentAssembly.BuildSubAgentOptions(NewInput(mode: EAgentPermissionMode.FullAuto));

        Assert.NotNull(options);
        Assert.False(options!.DisableToolAutoApproval); //中间件必须在,否则规则等于没设
        List<Func<ToolAutoApprovalRuleContext, ValueTask<bool>>> rules =
            options.ToolApprovalAgentOptions!.AutoApprovalRules!.ToList();
        Assert.Equal(ApprovalModeMapper.BuildRules(EAgentPermissionMode.FullAuto).Count, rules.Count);
    }

    /// <summary>
    /// <b>子会话必须接上历史持久化。</b>
    ///
    /// 这条不是洁癖：<c>AgentOptionsFactory.CreateSubAgentBaseOptions</c> 不设
    /// <c>ChatHistoryProvider</c>（从前子代理是一次性的纯工具循环，不需要落盘），
    /// 所以子会话这条路<b>必须自己补上</b>。漏了的表现是完全静默——子代理照跑、日志照出，
    /// 而 <c>ChatSession.History</c> 恒空：窗口一片空白、连派出去的那条任务都看不见、
    /// <c>HistoryAppended</c> 永不触发、续跑没有上下文可续。实机踩过一次。
    /// </summary>
    [Fact]
    public void SubSession_AlwaysPersistsItsHistory()
    {
        AgentAssemblyPlan plan = NewSubSessionPlan();

        SubAgentAssembly.SubSessionAssembly assembled = SubAgentAssembly.BuildSubSessionAssembly(plan);

        Assert.NotNull(assembled.Options.ChatHistoryProvider);
    }

    /// <summary>
    /// <b>委派档位不再覆盖权限档</b>（ADR 0112 修订）：完全自动档派一位评审出去，它拿到的审批规则
    /// 就是完全自动那一份，不被档位削成只读。这是「边界只剩权限档」的唯一实现点
    /// （<c>BuildSubSessionAssembly</c> 里那段 <c>ForceReadOnly ? ReadOnly : profile.PermissionMode</c>），
    /// 从前没有测试覆盖它——别让它在某次清理里悄悄变回「按档位判」。
    /// </summary>
    [Theory]
    [InlineData(ESubAgentType.General)]
    [InlineData(ESubAgentType.Explorer)]
    [InlineData(ESubAgentType.Reviewer)]
    [InlineData(ESubAgentType.Designer)]
    public void SubSession_InheritsParentPermission_ForEveryDelegationTier(ESubAgentType type)
    {
        SubAgentAssembly.SubSessionAssembly assembled = SubAgentAssembly.BuildSubSessionAssembly(
            NewSubSessionPlan(mode: EAgentPermissionMode.FullAuto, type: type));

        Assert.Equal(ApprovalModeMapper.BuildRules(EAgentPermissionMode.FullAuto).Count,
            assembled.Options.ToolApprovalAgentOptions!.AutoApprovalRules!.Count());
    }

    /// <summary>脑不受这条影响：它<b>恒</b>只读，父会话完全自动也不放开（ADR 0082）</summary>
    [Fact]
    public void SubSession_BrainIsForcedReadOnly_RegardlessOfParent()
    {
        SubAgentAssembly.SubSessionAssembly assembled = SubAgentAssembly.BuildSubSessionAssembly(
            NewSubSessionPlan(mode: EAgentPermissionMode.FullAuto, type: ESubAgentType.Brain));

        Assert.Equal(ApprovalModeMapper.BuildRules(EAgentPermissionMode.ReadOnly).Count,
            assembled.Options.ToolApprovalAgentOptions!.AutoApprovalRules!.Count());
    }

    /// <summary>
    /// <b>点名的子智能体翻回普通角色后，它的老子会话不能装回工具。</b>
    ///
    /// 翻转时 <c>Tools</c> 刻意不清（翻回来不丢配置），而子会话分支从前只看
    /// <c>profile.SubAgent</c>、不查身份——于是一个陪聊角色会按残留配置挂上 shell，
    /// 工作目录还是空串（ADR 0043「已定」）。界面锁住了翻转，但老 JSON 与用户改过的内置卡副本绕得过去。
    /// </summary>
    [Fact]
    public async Task SubSession_OfCharacterNoLongerAgent_MountsNoTools()
    {
        CharacterData character = new()
        {
            CharacterId = "writer",
            IsAgent = false,
            Tools = new AgentToolConfig { EnableShellExecution = true, EnableFileAccess = true },
        };
        AgentAssemblyPlan plan = new()
        {
            Profile = new AgentBuildProfile
            {
                Character = character,
                PermissionMode = EAgentPermissionMode.AutoEdit,
                SubAgent = new SubAgentIdentity("parent-1", ESubAgentType.General, "Writer"),
            },
            WorkingDirectory = TestWorkingDirectory,
        };

        await using AgentHandle handle = AgentAssembler.Assemble(plan);

        Assert.Null(handle.ChatOptions?.Tools);
    }

    private static AgentAssemblyPlan NewSubSessionPlan(AgentToolConfig? parentConfig = null,
        bool imageModelsConfigured = false, EAgentPermissionMode mode = EAgentPermissionMode.AutoEdit,
        ESubAgentType type = ESubAgentType.General)
    {
        CharacterData character = new()
        {
            CharacterId = nameof(DefaultCharacter.AnonymousAgent),
            IsAgent = true,
            Tools = new AgentToolConfig { EnableShellExecution = false },
        };
        return new AgentAssemblyPlan
        {
            Profile = new AgentBuildProfile
            {
                Character = character,
                PermissionMode = mode,
                SubAgent = new SubAgentIdentity("parent-1", type, string.Empty),
            },
            WorkingDirectory = TestWorkingDirectory,
            SubAgentParentConfig = parentConfig,
            ImageModelsConfigured = imageModelsConfigured,
        };
    }

    /// <summary>
    /// 子代理工具集里绝不能有<b>往下委派</b>的那两把：那是无限递归，
    /// 本地模型会被层层嵌套的子代理占满。连完全自动档也不例外。
    ///
    /// 子代理可以有一把自己的 <c>SendMessage</c>（给主代理发消息，<see cref="ParentMessageTool"/>）——
    /// 收件人固定是派活者、不再往下开，递归无从发生。区别只在参数：委派那把带 <c>to</c>，这把只有正文。
    /// </summary>
    [Theory]
    [InlineData(EAgentPermissionMode.ReadOnly)]
    [InlineData(EAgentPermissionMode.AutoEdit)]
    [InlineData(EAgentPermissionMode.FullAuto)]
    public void SubAgentTools_DoNotIncludeSubAgentItself(EAgentPermissionMode mode)
    {
        // 子会话的工具集里绝不能有委派工具（新开与带 to 的续聊），否则可以无限套娃
        IList<AITool> tools = ToolsOf(SubAgentAssembly.BuildSubAgentOptions(NewInput(mode: mode)));
        IReadOnlyList<string> names = tools.OfType<AIFunction>().Select(x => x.Name).ToList();
        Assert.DoesNotContain(SubAgentTool.ToolName, names);

        // 子代理自己那把 SendMessage 只收正文：<b>恰好一把</b>、没有 to 可填、没有新开可触发。
        // 用 Single 而不是 FirstOrDefault:委派那把（带 to）若误挂,同名下会数出两把
        AIFunction[] sendMessages = tools.OfType<AIFunction>()
            .Where(x => x.Name == ParentMessageTool.ToolName).ToArray();
        Assert.Single(sendMessages);
        Assert.False(sendMessages[0].JsonSchema.TryGetProperty("properties", out JsonElement properties)
                      && properties.TryGetProperty("to", out _));
    }

    /// <summary>
    /// 子代理（通用档）恒有一把给主代理发消息的 SendMessage；脑没有（ADR 0082：同步、有界、只读，
    /// 可被追问、不主动开口），场合表里脑那档不含 <see cref="EAgentCapability.ParentMessage"/>
    /// </summary>
    [Fact]
    public void SubAgentGetsParentMessage_ButBrainDoesNot()
    {
        List<string> general = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(NewInput()));
        Assert.Contains(ParentMessageTool.ToolName, general);

        List<string> brain = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Brain }));
        Assert.DoesNotContain(ParentMessageTool.ToolName, brain);
    }

    /// <summary>
    /// 主代理特有的那批不下放给子代理：它拿的是一份任务书，不需要再自己装载指令
    /// （技能）、排定时任务，也没有会话可供检索记忆。
    /// </summary>
    [Fact]
    public void SubAgentTools_ExcludeMainAgentOnlyTools()
    {
        AgentToolConfig config = new() { EnableKnowledgeSearchTool = true, EnableScheduledTasks = true };
        List<string> names = ToolNamesOf(SubAgentAssembly.BuildSubAgentOptions(
            NewInput(config, EAgentPermissionMode.FullAuto)));

        Assert.DoesNotContain(KnowledgeTool.ToolName, names);
        Assert.DoesNotContain(SchedulerTools.ToolName, names);

        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput(config, EAgentPermissionMode.FullAuto));
        Assert.True(options!.DisableAgentSkillsProvider);
        Assert.True(options.DisableTodoProvider);
        Assert.True(options.DisableFileMemory);
    }

    /// <summary>
    /// 无人值守兜底必须真的设上：定时任务到点后没人按停止，
    /// 一个死循环的子代理会一直烧本地模型。子代理能改东西之后这条更承重。
    /// </summary>
    [Fact]
    public void SubAgent_HasIterationCap()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(NewInput());

        Assert.NotNull(options);
        Assert.Equal(SubAgentTool.MaxIterations, options!.MaximumIterationsPerRequest);
    }

    /// <summary>脑是有界活：内部工具轮压到 <see cref="BrainTool.MaxIterations"/>，到顶返回已得部分（ADR 0082）</summary>
    [Fact]
    public void Brain_HasTightIterationCap()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { SubAgentProfile = SubAgentProfile.Brain });

        Assert.NotNull(options);
        Assert.Equal(BrainTool.MaxIterations, options!.MaximumIterationsPerRequest);
    }

    /// <summary>脑挂在 SubAgent 能力档下：委派开它就开，能力归属登记为 SubAgent（编辑页开关显示用）</summary>
    [Fact]
    public void MainAgent_MountsBrainUnderSubAgentCapability()
    {
        AgentToolResources resources = new()
        {
            Paths = new AgentPathResolver(TestWorkingDirectory, ""),
            Delegation = () => SubAgentTool.Create(new SubAgentTool.LaunchContext
            {
                ParentSessionId = "parent",
                Profile = SubAgentProfile.General,
                Roster = [],
            }),
            Brain = () => BrainTool.Create(new SubAgentTool.LaunchContext
            {
                ParentSessionId = "parent",
                Profile = SubAgentProfile.Brain,
                Roster = [],
            }),
        };

        List<AgentToolEntry> entries = AgentToolsetBuilder.Build(
            new AgentToolConfig { EnableSubAgent = true }, EAgentToolScope.Main, resources);

        Assert.Contains(entries, x => x.Capability == EAgentCapability.SubAgent && x.Tool.Name == BrainTool.ToolName);
        // 关闭委派能力档就一并关脑（同一档，不另开开关）
        Assert.DoesNotContain(AgentToolsetBuilder.Build(
                new AgentToolConfig { EnableSubAgent = false }, EAgentToolScope.Main,
                new AgentToolResources { Paths = new AgentPathResolver(TestWorkingDirectory, "") }),
            x => x.Tool.Name == BrainTool.ToolName);
    }

    /// <summary>
    /// 子代理与主代理同一口径：harness 段为空。
    /// 框架默认那段的身份句会和子代理指令里的个性化段（# 主题 等）抢身份(见 ADR 0004)。
    /// 基座层（<see cref="AgentBasePrompts.Base"/>）已清空，不再断言它的正文
    /// </summary>
    [Fact]
    public void SubAgent_KeepsItsOwnInstructions()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(NewInput());

        Assert.NotNull(options);
        Assert.Equal(string.Empty, options!.HarnessInstructions);
        Assert.DoesNotContain("helpful AI assistant", options.ChatOptions?.Instructions);
    }

    /// <summary>
    /// 子智能体<b>不能比派活的那一个能力更大</b>。名单里挂一个开着 shell 的子智能体，
    /// 不该给关掉了 shell 的父智能体开后门——生效配置取两者交集。
    /// </summary>
    [Fact]
    public void SubAgentCapabilities_NeverExceedTheParent()
    {
        AgentToolConfig parent = new() { EnableShellExecution = false, EnableWebSearch = false };
        AgentToolConfig child = new() { EnableShellExecution = true, EnableWebSearch = true };

        AgentToolConfig effective = child.Intersect(parent);

        Assert.False(effective.EnableShellExecution);
        Assert.False(effective.EnableWebSearch);
        Assert.True(effective.EnableFileAccess); //两边都开的仍然开
    }

    /// <summary>
    /// 交集对禁用清单取<b>并集</b>：任一侧禁掉的技能都不该出现在子智能体那儿。
    /// </summary>
    [Fact]
    public void SubAgentDisabledSkills_AreTheUnionOfBothSides()
    {
        AgentToolConfig parent = new() { DisabledSkills = { "a" } };
        AgentToolConfig child = new() { DisabledSkills = { "b" } };

        List<string> effective = child.Intersect(parent).DisabledSkills;

        Assert.Contains("a", effective);
        Assert.Contains("b", effective);
    }

    /// <summary>
    /// 点名的子智能体：人格是身份本身（角色卡已说"我是谁"）。无主题时 # 主题 段没有
    /// 可说的信息、整段省略（与主代理同一口径，见 ADR 0005）。
    /// </summary>
    [Fact]
    public void NamedSubAgent_PutsItsPersonaFirst()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with { Persona = "I am the research specialist", Name = "Researcher" });

        Assert.NotNull(options);
        string instructions = options!.ChatOptions?.Instructions ?? string.Empty;
        Assert.Equal("Researcher", options.Name);
        // 人格必须出场；裸卡由装配层补「# 你是谁」标题(与主代理同一口径)
        int persona = instructions.IndexOf("I am the research specialist", StringComparison.Ordinal);
        Assert.True(persona >= 0, "角色人格丢了");
        // 无主题时 SubAgentTopic 段正文为空、不生成（Boundary 句已置空）。
        // 主题标题「# 主题」与人格标题（「# 角色」，CharacterSection 给裸卡补）不同名，
        // 段若生成计数就不是 0。
        Assert.Equal(0, instructions.Split(AgentPromptHeadings.SubAgentTopic).Length - 1);
    }

    /// <summary>
    /// 子代理<b>不装人格锚段</b>（<c># 记着</c>）：回锚是主代理/群成员专有的 recency 手段，
    /// 子代理拿的是一份任务书，身份由人格段与 # 主题 段承担（合并口径：子代理不加锚段）。
    /// 输入拼到能拼的最满，锚段也必须缺席。
    /// </summary>
    [Fact]
    public void SubAgentInstructions_OmitPersonaAnchor()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: EAgentPermissionMode.FullAuto) with
            {
                Persona = "I am the research specialist",
                Name = "Researcher",
                Role = "senior C# reviewer",
                ShellTool = StubShellTool(),
                PythonOutputDirectory = "/tmp/uiharu-room-test/ws/12345678",
                OutputFolderName = "ws-seg/12345678",
            });

        Assert.NotNull(options);
        string instructions = options!.ChatOptions?.Instructions ?? string.Empty;
        Assert.DoesNotContain(AgentPromptHeadings.PersonaAnchor, instructions);
    }

    /// <summary>给了主题时，主题收进 # 主题 段且排在人格之后——"主题放主题段"这个设计被钉住</summary>
    [Fact]
    public void NamedSubAgent_TopicGoesIntoTheTopicSection()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with
            {
                Persona = "I am the research specialist",
                Name = "Researcher",
                Role = "senior C# reviewer",
            });

        Assert.NotNull(options);
        string instructions = options!.ChatOptions?.Instructions ?? string.Empty;
        int persona = instructions.IndexOf("I am the research specialist", StringComparison.Ordinal);
        // 首个「# 角色」是 CharacterSection 给裸卡补的人格标题，主题段标题从人格之后找
        int topicSection = instructions.IndexOf(AgentPromptHeadings.SubAgentTopic, persona, StringComparison.Ordinal);
        Assert.True(persona >= 0, "人格必须在场");
        Assert.True(topicSection > persona, "主题段必须排在人格之后");
        Assert.Contains("senior C# reviewer", instructions);
    }

    /// <summary>
    /// 提示语里用反引号指名的工具，必须真实存在于同一份装配出来的工具集里。
    /// 这条曾经不成立：子代理指令写着 <c>web_search</c> / <c>web_fetch</c>，
    /// 而工具实际叫 WebSearch / WebFetch——指挥模型去调不存在的工具，
    /// 只会换来一次工具调用失败，实机上极难归因。
    /// 约定因此是：提示语提到工具一律写 `反引号 + 工具的 ToolName 常量`。
    ///
    /// 这条不变量同时也是「子代理提示词不开放给调用方 AI」的理由：
    /// 固定段里的工具名由我们保证存在，而调用方看不见子代理挂了哪些工具。
    /// </summary>
    [Theory]
    [InlineData(EAgentPermissionMode.AutoEdit)]
    [InlineData(EAgentPermissionMode.FullAuto)]
    public void SubAgentInstructions_OnlyNameToolsThatExist(EAgentPermissionMode mode)
    {
        // 输入拼到能拼的最满:命令行/Python/房间段都进被校验的指令。
        // 从前 ShellTool/PythonOutputDirectory 不设,这几段根本不出现,
        // 于是它们的反引号违例(如裸 `python`)绕过了这条不变量
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput(mode: mode) with
            {
                ShellTool = StubShellTool(),
                PythonOutputDirectory = "/tmp/uiharu-room-test/ws/12345678",
                OutputFolderName = "ws-seg/12345678",
            });

        Assert.NotNull(options);
        ChatOptions chatOptions = options!.ChatOptions!;
        HashSet<string> mounted = new(chatOptions.Tools!.OfType<AIFunction>().Select(x => x.Name),
            StringComparer.Ordinal);

        MatchCollection mentioned = Regex.Matches(chatOptions.Instructions ?? string.Empty, "`([^`]+)`");
        Assert.NotEmpty(mentioned); //反引号写法本身也要在,否则这条不变量会空转

        foreach (Match match in mentioned)
        {
            string name = match.Groups[1].Value;
            Assert.True(mounted.Contains(name),
                $"子代理指令里指名了工具 `{name}`,但装配出来的工具集里没有它。已装配:{string.Join(", ", mounted)}");
        }
    }

    /// <summary>
    /// 子代理也认得草稿目录（派活者那一间）：需要审批的操作本就问到用户那里，
    /// 测试脚本有地方去，就不必为它们多弹一次。身上有写能力才说——
    /// 探索档无写工具又无 shell，说了也只是指一个写不进去的目录
    /// </summary>
    [Fact]
    public void SubAgentInstructions_StateTheOutputRoom_WhenItCanWrite()
    {
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput(mode: EAgentPermissionMode.FullAuto) with { OutputFolderName = "ws-seg/12345678" })!
            .ChatOptions!.Instructions!;

        Assert.Contains("草稿目录 $DRAFT（与派活者共用）", instructions);
    }

    /// <summary>草稿目录段教的简写跟 shell 走：PowerShell 下写 $DRAFT 会静默展开成空串</summary>
    [Fact]
    public void SubAgentInstructions_TeachTheShellsDraftShorthand()
    {
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput(mode: EAgentPermissionMode.FullAuto) with
                {
                    ShellTool = StubShellTool(),
                    ShellBinary = "/usr/local/bin/pwsh",
                    OutputFolderName = "ws-seg/12345678",
                })!
            .ChatOptions!.Instructions!;

        Assert.Contains("$env:DRAFT/文件名", instructions);
    }

    /// <summary>子代理的 Python 段同样不复述房间与引用格式</summary>
    [Fact]
    public void SubAgentPythonDiscipline_DoesNotRepeatTheRoom()
    {
        SubAgentAssembly.SubAgentAssemblyInput input = NewInput(mode: EAgentPermissionMode.FullAuto) with
        {
            ShellTool = StubShellTool(),
            PythonOutputDirectory = "/tmp/uiharu-room-test/ws/12345678",
            OutputFolderName = "ws-seg/12345678",
        };

        string instructions = SubAgentAssembly.BuildSubAgentOptions(input)!
            .ChatOptions!.Instructions!;

        // 房间路径一次都不出现：子代理只认简写，也不给链接格式(它的正文不进用户对话,
        // 交出去的是报告,展示归派活方),于是派生的 file URI 也没有
        Assert.Contains(".py", instructions);
        Assert.DoesNotContain("12345678", instructions);
        Assert.DoesNotContain("写到这个目录", instructions);
    }

    /// <summary>
    /// 装配层<b>不再追加</b>「# 工作循环」——工作循环已并入基座层（<see cref="AgentBasePrompts.Base"/>）。
    ///
    /// 这条曾经不成立，而且是静默的：新建智能体时工作循环那一段会被预填进角色卡，
    /// 而子代理装配又在末尾无条件追加同一份常量——于是点名一个子智能体时，
    /// 「# 工作循环」在同一份系统提示里逐字出现两遍，每轮都多付一遍钱（ADR 0004 时期）。
    ///
    /// 只断「不得两次」而<b>不断「必须一次」</b>：用户可以把角色卡改得面目全非，
    /// 那时强断存在反而会把合法用法判成错误。
    /// </summary>
    [Fact]
    public void NamedSubAgent_DoesNotRepeatTheWorkLoop()
    {
        HarnessAgentOptions? options = SubAgentAssembly.BuildSubAgentOptions(
            NewInput() with
            {
                Persona = "I am the research specialist\n\n# 工作循环\n- 先把事实弄清楚再动手。",
                Name = "Researcher",
            });

        string instructions = options!.ChatOptions?.Instructions ?? string.Empty;
        Assert.Equal(1, instructions.Split("# 工作循环").Length - 1);
    }

    /// <summary>
    /// 子代理的段序必须与主代理<b>同构</b>：路径事实排在所有纪律之前。
    ///
    /// 这条曾经不成立，而两边的说法是直接矛盾的——主代理侧注释写着
    /// 「工作目录排在最前，后面每一段纪律都以路径怎么写为前提」，
    /// 子代理侧却把工作目录放在整段 shell 纪律<b>之后</b>。
    /// 两处各手写一套 <c>StringBuilder</c> 编排时，没有任何东西拦得住这种漂移。
    /// </summary>
    [Fact]
    public void SubAgentInstructions_PutPathFactsBeforeDisciplines()
    {
        // 命令行纪律段与文件操作段都已退役(f224a4c6 / 7a2dec2d),输入拼满让
        // 还活着的纪律段(草稿目录/Python)都出现,工作目录是否排在最前才验得到
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput(mode: EAgentPermissionMode.FullAuto) with
                {
                    ShellTool = StubShellTool(),
                    PythonOutputDirectory = "/tmp/uiharu-room-test/ws/12345678",
                    OutputFolderName = "ws-seg/12345678",
                })!
            .ChatOptions!.Instructions!;

        int directories = instructions.IndexOf(AgentPromptHeadings.Directories("##"), StringComparison.Ordinal);
        Assert.True(directories >= 0, "子代理必须有目录段");

        // 只断还活着的纪律段:Python 排在目录段之后
        Assert.True(instructions.IndexOf(AgentPromptHeadings.Python, StringComparison.Ordinal) > directories,
            "Python 段跑到了目录段之前");
    }

    /// <summary>
    /// 脑<b>恒只读</b>（ADR 0082），所以它的提示词里不许出现写工具——纪律按装配结果说话，
    /// 而脑压根没挂写工具（委派四档不同：它们挂着写工具，边界交给审批档）。
    ///
    /// 这条曾经不成立，而且缺口是双向的：只读侧连一句文件纪律都拿不到
    /// （上下文卫生、contextLines、limit=-1 全都没有），而通用档虽有 `Edit`/`Write`
    /// 却同样拿不到修改纪律——它收到的 shell 纪律里反倒指名了 `Edit`。
    /// 文件操作段把写那几条按条件拼接之后，脑那一侧依然只有读那几条，不指名 `Edit`/`Write`。
    /// </summary>
    [Fact]
    public void BrainSubAgent_GetsBrainDisciplineButNotWriteDiscipline()
    {
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput(mode: EAgentPermissionMode.FullAuto) with
                {
                    SubAgentProfile = SubAgentProfile.Brain,
                })!
            .ChatOptions!.Instructions!;

        Assert.Contains(AgentPromptHeadings.Tools, instructions); //工具段必须在
        Assert.Contains(SubAgentPrompts.BrainDiscipline, instructions); //脑纪律必须在身份段
        // 协作段与通用档共用主体(BrainCollaboration),当前提示词里协作段就含
        // 「使用 SendMessage 发消息询问」——以当前提示词为准,不钉"脑不出现 SendMessage"
        // 工具侧已无 Glob（S4 钉住），纪律侧也必须不点名它——提示语指名的工具必须真实存在
        Assert.DoesNotContain("`Glob`", instructions);
        // 文件操作段退役后读纪律也不在提示词里了(7a2dec2d),但「脑不指名写工具」仍成立
        Assert.DoesNotContain("`Edit`", instructions);
        Assert.DoesNotContain("`Write`", instructions);
    }

    private static AITool StubShellTool() => AIFunctionFactory.Create((string command) => command,
        new AIFunctionFactoryOptions { Name = CharacterRunnerFactory.ShellToolName });

    /// <summary>脑不认草稿目录：只读的它本来也写不进去</summary>
    [Fact]
    public void SubAgentInstructions_OmitOutputRoom_ForBrain()
    {
        string instructions = SubAgentAssembly.BuildSubAgentOptions(
                NewInput(mode: EAgentPermissionMode.FullAuto) with
                {
                    SubAgentProfile = SubAgentProfile.Brain, OutputFolderName = "ws-seg/12345678",
                })!
            .ChatOptions!.Instructions!;

        Assert.DoesNotContain("$DRAFT", instructions);
    }
    
    /// <summary>限内短文本原样返回:截断语义的调用侧测试见 SubAgentInstructions_InheritWorkspaceInstructions</summary>
    [Fact]
    public void WorkspaceInstructions_ShortTextPassesThrough()
    {
        const string rule = "Always use absolute paths in this repo.";
        Assert.Equal($"{AgentPromptHeadings.Workspace}\n\n{rule}",
            AgentInstructionsComposer.WorkspaceSection(rule));
    }

    /// <summary>截断点落在行边界上,不把一行拦腰砍断</summary>
    [Fact]
    public void WorkspaceInstructions_CutFallsOnALineBoundary()
    {
        string head = string.Join('\n', Enumerable.Range(0, 100).Select(i => $"rule-{i}"));
        string section = AgentInstructionsComposer.TruncateWorkspaceInstructions(
            head + "\n" + new string('y', AgentInstructionsComposer.MaxWorkspaceInstructionsChars));

        Assert.Contains("rule-99", section);
        Assert.DoesNotContain("rule-99\nrule-99", section); //行完整,无半截
        Assert.DoesNotContain(new string('y', 100), section);
    }

    /// <summary>
    /// 报告只取<b>最后一次工具调用之后</b>的正文。框架默认工作循环要求 agent
    /// 在工具调用之间解释进展，于是全程正文里绝大部分是「我接下来去看 X」的旁白；
    /// 全拼起来交给主代理等于把子代理的思考过程塞回主上下文——正是委派要避免的那件事。
    /// </summary>
    [Fact]
    public void Report_TakesOnlyTheTextAfterTheLastToolCall()
    {
        SubAgentTool.ReportAccumulator accumulator = new();
        accumulator.Add(new TextContent("Let me look at the config first."));
        accumulator.Add(new FunctionCallContent("c1", "Read", new Dictionary<string, object?>()));
        accumulator.Add(new TextContent("Found it. Now checking the tests."));
        accumulator.Add(new FunctionCallContent("c2", "Grep", new Dictionary<string, object?>()));
        accumulator.Add(new TextContent("Conclusion: the flag defaults to true."));

        string report = accumulator.Build(timedOut: false);

        Assert.Equal("Conclusion: the flag defaults to true.", report);
        Assert.DoesNotContain("Let me look", report);
        Assert.DoesNotContain("Now checking", report);
    }

    /// <summary>思考段属过程，永远不进报告（否则主上下文里会多出一份子代理的内心戏）。</summary>
    [Fact]
    public void Report_ExcludesReasoning()
    {
        SubAgentTool.ReportAccumulator accumulator = new();
        accumulator.Add(new TextReasoningContent("Hmm, maybe it is in Configs?"));
        accumulator.Add(new TextContent("The flag lives in AgentSettingConfig."));

        Assert.Equal("The flag lives in AgentSettingConfig.", accumulator.Build(timedOut: false));
    }

    /// <summary>
    /// 收尾总结缺失时（轮次到顶/超时）退回全程旁白，但必须明确标注那不是结论——
    /// 不标注的话主代理会把子代理的中间猜测当成它的判断。
    /// </summary>
    [Fact]
    public void Report_FallsBackToCommentary_AndSaysSo()
    {
        SubAgentTool.ReportAccumulator accumulator = new();
        accumulator.Add(new TextContent("Checking the first file."));
        accumulator.Add(new FunctionCallContent("c1", "Read", new Dictionary<string, object?>()));

        string report = accumulator.Build(timedOut: false);

        Assert.Contains("不是结论", report);
        Assert.Contains("Checking the first file.", report);
    }

    [Fact]
    public void Report_NotesTheTimeout()
    {
        SubAgentTool.ReportAccumulator accumulator = new();
        accumulator.Add(new TextContent("Partial findings."));

        string report = accumulator.Build(timedOut: true);

        Assert.Contains("Partial findings.", report);
        Assert.Contains("时间上限", report);
    }

    [Fact]
    public void SubAgent_NotMounted_WhenAllCapabilitiesDisabled()
    {
        // 能力全关时主代理侧探测不到能力工具（HasCapabilityTools），委派工具不挂——
        // 派一个什么能力都没有的子代理出去没有意义；但子代理装配仍存在：
        // 恒挂的 SendMessage（给主代理）与能力开关无关
        AgentToolConfig config = new()
        {
            EnableFileAccess = false,
            EnableWebSearch = false,
            EnableVisionTool = false,
            // 扩展默认全给（ADR 0079），要「全关」得把内置的也禁掉
            DisabledExtensions = [..BuiltinExtensions.Names],
        };

        Assert.False(SubAgentAssembly.HasCapabilityTools(NewInput(config))); //主代理侧探测不到能力,不挂委派
        Assert.NotNull(SubAgentAssembly.BuildSubAgentOptions(NewInput(config))); //但装配仍在:恒挂的 SendMessage 让它能联系主代理
    }
}

/// <summary>
/// 不变量之三：<b>装配快照的相等性语义</b>。
/// 相等 = 不重建;任一装配输入变化 = 重建;
/// 角色扮演档对 agent 侧配置免疫(工具类输入归零)。
/// </summary>
public class AssemblySnapshotTests
{
    /// <summary>
    /// 快照与装配现在<b>同一个入参</b>（profile），而 profile 只由这一个方法从会话构造。
    /// 这条测试守的是那道接缝：漏搬一个字段，症状是「改了设置不重建 agent」——
    /// 实机表现为改完权限档/工作目录不生效，而且极难归因。
    /// </summary>
    [Theory]
    [InlineData("workspace")]
    [InlineData("permission")]
    [InlineData("preauth")]
    [InlineData("params")]
    public void FactsFromAProfile_ReactToEverySessionFieldTheyDependOn(string dimension)
    {
        AgentAssemblyFacts baseline = AgentAssemblyFacts.Capture(
            AgentBuildProfile.FromSession(NewSession()));

        ChatSession changed = NewSession();
        switch (dimension)
        {
            case "workspace": changed.WorkspacePath = "/other"; break;
            case "permission": changed.PermissionModeIndex = 2; break;
            case "preauth": changed.PreAuthorizedShellPatterns = ["git status*"]; break;
            //会话参数经模板渲染进系统提示,故要用一个真的引用了它的模板
            case "params": changed.CustomParams["tone"] = "curt"; break;
        }

        Assert.NotEqual(baseline, AgentAssemblyFacts.Capture(AgentBuildProfile.FromSession(changed)));
    }

    /// <summary>
    /// ADR 0026:产出房间名只认 id8,改标题既不搬目录也不换目录,不该触发重建。
    /// 旧布局「标题进目录名」会在这里 <b>应当相等</b>——那条用例已随新布局删除。
    /// </summary>
    [Fact]
    public void FactsFromAProfile_AreStable_WhenOnlyTitleChanges()
    {
        ChatSession changed = NewSession();
        changed.Title = "另一个标题";

        Assert.Equal(
            AgentAssemblyFacts.Capture(AgentBuildProfile.FromSession(NewSession())),
            AgentAssemblyFacts.Capture(AgentBuildProfile.FromSession(changed)));
    }

    [Fact]
    public void FactsFromAProfile_AreStable_WhenNothingChanged()
    {
        Assert.Equal(
            AgentAssemblyFacts.Capture(AgentBuildProfile.FromSession(NewSession())),
            AgentAssemblyFacts.Capture(AgentBuildProfile.FromSession(NewSession())));
    }

    /// 带 CharacterData 的构造:让会话当场就位,不去问全局角色库(那有并发初始化隐患)
    private static ChatSession NewSession()
    {
        CharacterData character = NewAgentCharacter();
        character.Template = "语气：{{$tone}}"; //会话参数只有被模板引用才会进系统提示
        ChatSession session = new("t", character)
        {
            IsTransient = true,
            WorkspacePath = "/ws",
            PermissionModeIndex = 1,
            // 会话 id 写死:它进快照(产出房间名按会话分,见 AgentOutputLayout),
            // 每次新建都换一个的话,「改了某个字段就该重建」那几条会因为 id 不同而<b>假绿</b>
            SessionId = "0123456789abcdef0123456789abcdef",
        };
        session.CustomParams["tone"] = "neutral";
        return session;
    }

    private static CharacterData NewAgentCharacter(AgentToolConfig? tools = null)
    {
        return new CharacterData
        {
            CharacterId = "agent", IsAgent = true, Tools = tools ?? new AgentToolConfig(),
        };
    }

    [Fact]
    public void SameInputs_ProduceEqualSnapshots()
    {
        AgentAssemblyFacts first = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1,
            });
        AgentAssemblyFacts second = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1,
            });

        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("mcp")]
    [InlineData("permission")]
    [InlineData("workspace")]
    [InlineData("preauth")]
    [InlineData("instructions")]
    [InlineData("todolist")]
    [InlineData("agentmode")]
    [InlineData("vision-model")]
    [InlineData("subagent")]
    [InlineData("skills")]
    [InlineData("mcp-servers")]
    public void ChangedInput_ProducesDifferentSnapshot(string dimension)
    {
        AgentAssemblyFacts baseline = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1,
            });

        AgentToolConfig changedConfig = new();
        string instructions = "prompt";
        string? workspace = "/ws";
        EAgentPermissionMode permission = EAgentPermissionMode.AutoEdit;
        IReadOnlyList<string>? preAuthorized = null;
        int mcpRevision = 1;
        bool modelSupportsVision = false;
        // 布尔维度一律翻转默认值,不写死 true/false——默认值调整不该让测试失效
        switch (dimension)
        {
            case "shell": changedConfig.EnableShellExecution = !changedConfig.EnableShellExecution; break;
            case "mcp": mcpRevision = 2; break;
            case "permission": permission = EAgentPermissionMode.FullAuto; break;
            case "workspace": workspace = "/other"; break;
            case "preauth": preAuthorized = ["git status*"]; break;
            case "instructions": instructions = "edited prompt"; break; //角色卡/会话参数编辑经此显形
            case "todolist": changedConfig.EnableTodoList = !changedConfig.EnableTodoList; break;
            case "agentmode": changedConfig.EnableAgentMode = !changedConfig.EnableAgentMode; break;
            case "vision-model": modelSupportsVision = true; break; //视觉↔非视觉模型切换触发重建
            case "subagent": changedConfig.EnableSubAgent = !changedConfig.EnableSubAgent; break;
            case "skills": changedConfig.DisabledSkills.Add("some-skill"); break;
            //改完扩展名单不重建的话,系统提示里还是旧名单——与子智能体名单同一类坑
            case "mcp-servers": changedConfig.DisabledExtensions.Add("some-server"); break;
        }

        AgentAssemblyFacts changed = AgentAssemblyFacts.Capture(NewAgentCharacter(changedConfig),
            new AgentAssemblyInputs
            {
                Instructions = instructions, WorkspacePath = workspace, Permission = permission,
                PreAuthorizedShellPatterns = preAuthorized, McpRevision = mcpRevision,
                ModelSupportsVision = modelSupportsVision,
            });

        Assert.NotEqual(baseline, changed);
    }

    private static CharacterData NewSubAgent(string id, string name, string description = "")
    {
        return new CharacterData
        {
            CharacterId = id, IsAgent = true, CharacterName = name, Description = description,
        };
    }

    /// <summary>
    /// 子智能体名单是装配输入。名单连同各自的名字与描述会固化进花名册，
    /// 不入快照的话：不关会话改完名单，回来派活仍按旧名单走
    /// </summary>
    [Fact]
    public void ChangedSubAgentRoster_ProducesDifferentSnapshot()
    {
        AgentAssemblyFacts baseline = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("helper", "Helper")],
            });
        AgentAssemblyFacts changed = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("helper", "Helper"), NewSubAgent("writer", "Writer")],
            });

        Assert.NotEqual(baseline, changed);
    }

    [Theory]
    [InlineData("Renamed", "")]
    [InlineData("Helper", "改过的描述")]
    public void RenamedOrRedescribedSubAgent_ProducesDifferentSnapshot(string name, string description)
    {
        //花名册给模型看的就是名字与描述,改了它们模型也该重新看见
        AgentAssemblyFacts baseline = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("helper", "Helper")],
            });
        AgentAssemblyFacts changed = AgentAssemblyFacts.Capture(NewAgentCharacter(),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("helper", name, description)],
            });

        Assert.NotEqual(baseline, changed);
    }

    /// <summary>
    /// 关掉子代理工具就不装花名册，此时名单怎么改都不该重建
    /// </summary>
    [Fact]
    public void SubAgentRoster_IsIgnored_WhenTheToolIsOff()
    {
        AgentToolConfig off = new() { EnableSubAgent = false };
        AgentAssemblyFacts first = AgentAssemblyFacts.Capture(NewAgentCharacter(off),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("helper", "Helper")],
            });
        AgentAssemblyFacts second = AgentAssemblyFacts.Capture(NewAgentCharacter(off),
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, MountedAgents = [NewSubAgent("writer", "Writer")],
            });

        Assert.Equal(first, second);
    }

    /// <summary>
    /// 普通角色对能力配置免疫：它们本来就不装工具，能力配置怎么改都不该让它们重建装配。
    /// </summary>
    [Fact]
    public void PromptOnlySnapshot_IsImmuneToToolConfigChanges()
    {
        AgentToolConfig configA = new();
        AgentToolConfig configB = new()
        {
            EnableFileAccess = false,
            EnableShellExecution = false,
            EnableWebSearch = false,
            EnableScheduledTasks = false,
            EnableVisionTool = false,
            EnableKnowledgeSearchTool = false,
            EnableSubAgent = false,
        };

        CharacterData a = new() { CharacterId = "rp", IsAgent = false, Tools = configA };
        CharacterData b = new() { CharacterId = "rp", IsAgent = false, Tools = configB };

        AgentAssemblyFacts first = AgentAssemblyFacts.Capture(a,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1,
            });
        AgentAssemblyFacts second = AgentAssemblyFacts.Capture(b,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/other", Permission = EAgentPermissionMode.FullAuto,
                PreAuthorizedShellPatterns = ["*"], McpRevision = 99,
            });

        Assert.Equal(first, second);
    }
}
