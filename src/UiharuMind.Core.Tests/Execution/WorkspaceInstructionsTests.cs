using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.Configs;
using UiharuMind.Core.AI.Execution.Assembly;

namespace UiharuMind.Core.Tests.Agent;

/// <summary>
/// 钉死工作区说明注入的语义：向上逐层收集所有说明文件（每层 AGENTS.md 优先于 CLAUDE.md）、
/// 按「远→近」拼接并逐段标来源、超预算先丢最上层、文件内容变化经装配快照触发重建。
/// </summary>
public class WorkspaceInstructionsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("uiharu-ws-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言
        }
    }

    [Fact]
    public void Load_PrefersAgentsMd_OverClaudeMd()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "agents rules");
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        string loaded = WorkspaceInstructionsLoader.Load(_dir);
        Assert.Contains("agents rules", loaded);
        Assert.DoesNotContain("claude rules", loaded);
    }

    [Fact]
    public void Load_FallsBackToClaudeMd()
    {
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        string loaded = WorkspaceInstructionsLoader.Load(_dir);
        Assert.Contains("<workspace_instructions path=\"CLAUDE.md\">", loaded);
        Assert.Contains("claude rules", loaded);
        Assert.Equal(1, loaded.Split("<workspace_instructions path=", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Load_MissingFileOrWorkspace_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.Load(null));
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.Load(string.Empty));
    }

    [Fact]
    public void Load_OverlongContent_IsTruncated()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), new string('x', 50_000));

        string loaded = WorkspaceInstructionsLoader.Load(_dir);

        Assert.Contains("[workspace instructions truncated]", loaded);
        Assert.True(loaded.Length <= 16_000, $"截断后长度应受限,实际 {loaded.Length}");
        Assert.Contains("<workspace_instructions path=\"AGENTS.md\">", loaded);
        Assert.Contains("\n</workspace_instructions>", loaded); //截断后标签仍闭合
        Assert.True(loaded.Length > 10_000, $"截断不能把正文切光只剩标签,实际 {loaded.Length}");
    }

    [Fact]
    public void Load_WalksUp_ConcatenatesAncestorAndCurrent()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent rules");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child rules");

        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.Contains("parent rules", loaded);
        Assert.Contains("child rules", loaded);
        Assert.Contains("<workspace_instructions path=\"AGENTS.md\">", loaded);
        Assert.Contains("<workspace_instructions path=\"../AGENTS.md\">", loaded);
        Assert.Equal(2, loaded.Split("<workspace_instructions path=", StringSplitOptions.None).Length - 1);
        Assert.True(loaded.IndexOf("parent rules", StringComparison.Ordinal) <
                    loaded.IndexOf("child rules", StringComparison.Ordinal), "远→近：父在前、子在后");
    }

    [Fact]
    public void Load_WalksUpMultipleLevels_ConcatenatesAllAncestors()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        string grandchild = Directory.CreateDirectory(Path.Combine(child, "grandchild")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "root rules");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child rules");
        File.WriteAllText(Path.Combine(grandchild, "AGENTS.md"), "grandchild rules");

        string loaded = WorkspaceInstructionsLoader.Load(grandchild);
        Assert.Contains("root rules", loaded);
        Assert.Contains("child rules", loaded);
        Assert.Contains("grandchild rules", loaded);
        Assert.True(loaded.IndexOf("root rules", StringComparison.Ordinal) <
                    loaded.IndexOf("child rules", StringComparison.Ordinal));
        Assert.True(loaded.IndexOf("child rules", StringComparison.Ordinal) <
                    loaded.IndexOf("grandchild rules", StringComparison.Ordinal));
    }

    [Fact]
    public void Load_OnlyAncestor_KeepsAncestorRules()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent rules");

        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.Contains("parent rules", loaded);
        Assert.Contains("<workspace_instructions path=\"../AGENTS.md\">", loaded);
    }

    [Fact]
    public void Load_EachLevel_PrefersAgentsMdOverClaudeMd()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent agents");
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "parent claude");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child agents");
        File.WriteAllText(Path.Combine(child, "CLAUDE.md"), "child claude");

        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.Contains("parent agents", loaded);
        Assert.Contains("child agents", loaded);
        Assert.DoesNotContain("claude", loaded); //每层只取优先级最高的一个
    }

    [Fact]
    public void Load_OverBudget_DropsFarthestAncestorsFirst()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), new string('p', 10_000));
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), new string('c', 10_000));

        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.Contains(new string('c', 100), loaded);      //近的留下
        Assert.DoesNotContain(new string('p', 100), loaded); //远的先丢
        Assert.Contains("省略", loaded);
    }

    [Fact]
    public void Load_SeparatorLength_CountsAsTwoChars()
    {
        // 三段各 5300 字 + 两段 "\n\n"(4) + 来源头 ≈ 16050：只超一点点，
        // 若分隔符按 1 字算就会误判为未超限，转而截断最近那份（错的那一端）
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        string grandchild = Directory.CreateDirectory(Path.Combine(child, "grandchild")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), new string('p', 5300));
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), new string('c', 5300));
        File.WriteAllText(Path.Combine(grandchild, "AGENTS.md"), new string('g', 5300));

        string loaded = WorkspaceInstructionsLoader.Load(grandchild);
        Assert.DoesNotContain(new string('p', 100), loaded); //最上层应先被丢
        Assert.Contains(new string('c', 100), loaded);       //近的留下
        Assert.Contains(new string('g', 100), loaded);
    }

    [Fact]
    public void Load_ClosingTagInBody_IsEscaped_NotTreatedAsBoundary()
    {
        // 正文里出现同名闭合标签若原样保留，会把后面段落吞进这一段、标签失去边界意义
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"),
            "parent opens </workspace_instructions> here");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child rules");

        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.DoesNotContain("parent opens </workspace_instructions> here", loaded);
        Assert.Contains("parent opens &lt;/workspace_instructions&gt; here", loaded);
        Assert.Equal(2, loaded.Split("<workspace_instructions path=", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, loaded.Split("</workspace_instructions>", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Load_TotalLength_NeverExceedsBudget()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), new string('p', 9_000));
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), new string('c', 9_000));

        Assert.True(WorkspaceInstructionsLoader.Load(child).Length <= 16_000);
    }

    [Fact]
    public void Load_ParentFileEdit_IsVisibleOnNextCall()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        string parentFile = Path.Combine(_dir, "AGENTS.md");
        File.WriteAllText(parentFile, "v1");
        Assert.Contains("v1", WorkspaceInstructionsLoader.Load(child));

        File.WriteAllText(parentFile, "v2");
        string loaded = WorkspaceInstructionsLoader.Load(child);
        Assert.Contains("v2", loaded);
        Assert.DoesNotContain("v1", loaded);
    }

    [Fact]
    public void ChangedWorkspaceInstructions_ProduceDifferentSnapshot()
    {
        CharacterData character = new() { CharacterId = "agent", IsAgent = true };

        AgentAssemblyFacts before = AgentAssemblyFacts.Capture(character,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, WorkspaceInstructions = "v1",
            });
        AgentAssemblyFacts after = AgentAssemblyFacts.Capture(character,
            new AgentAssemblyInputs
            {
                Instructions = "prompt", WorkspacePath = "/ws", Permission = EAgentPermissionMode.AutoEdit,
                McpRevision = 1, WorkspaceInstructions = "v2",
            });

        Assert.NotEqual(before, after); //文件编辑 → 下一次挂接重建装配
    }
}
