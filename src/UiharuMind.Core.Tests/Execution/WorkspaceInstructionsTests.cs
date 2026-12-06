using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.Configs;
using UiharuMind.Core.AI.Execution.Assembly;

namespace UiharuMind.Core.Tests.Agent;

/// <summary>
/// 钉死工作区说明注入的语义：向上逐层找到第一个文件（当前层优先、AGENTS.md 优先于
/// CLAUDE.md）、超长截断、文件内容变化经装配快照触发重建。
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

        Assert.Equal("agents rules", WorkspaceInstructionsLoader.Load(_dir));
    }

    [Fact]
    public void Load_FallsBackToClaudeMd()
    {
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        Assert.Equal("claude rules", WorkspaceInstructionsLoader.Load(_dir));
    }

    [Fact]
    public void Load_MissingFileOrWorkspace_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.Load(null));
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.Load(string.Empty));
    }

    [Fact]
    public void ResolveFileName_PrefersAgentsMd_OverClaudeMd()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "agents rules");
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        Assert.Equal("AGENTS.md", WorkspaceInstructionsLoader.ResolveFileName(_dir));
    }

    [Fact]
    public void ResolveFileName_FallsBackToClaudeMd()
    {
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        Assert.Equal("CLAUDE.md", WorkspaceInstructionsLoader.ResolveFileName(_dir));
    }

    [Fact]
    public void ResolveFileName_MissingFileOrWorkspace_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.ResolveFileName(null));
        Assert.Equal(string.Empty, WorkspaceInstructionsLoader.ResolveFileName(string.Empty));
    }

    [Fact]
    public void Load_OverlongContent_IsTruncated()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), new string('x', 50_000));

        string loaded = WorkspaceInstructionsLoader.Load(_dir);

        Assert.Contains("[workspace instructions truncated]", loaded);
        Assert.True(loaded.Length < 17_000, $"截断后长度应受限,实际 {loaded.Length}");
    }

    [Fact]
    public void Load_WalksUp_WhenCurrentDirectoryHasNoInstructions()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent rules");

        Assert.Contains("parent rules", WorkspaceInstructionsLoader.Load(child));
    }

    [Fact]
    public void Load_WalksUpMultipleLevels_ToNearestAncestorWithInstructions()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        string grandchild = Directory.CreateDirectory(Path.Combine(child, "grandchild")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "root rules");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child rules");

        Assert.Contains("child rules", WorkspaceInstructionsLoader.Load(grandchild));
        Assert.DoesNotContain("root rules", WorkspaceInstructionsLoader.Load(grandchild));
    }

    [Fact]
    public void Load_CurrentDirectoryWins_OverAncestors()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent rules");
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "child rules");

        Assert.Equal("child rules", WorkspaceInstructionsLoader.Load(child));
    }

    [Fact]
    public void Load_WalkedUpFile_PrefersAgentsMdOverClaudeMd()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "agents rules");
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        Assert.Contains("agents rules", WorkspaceInstructionsLoader.Load(child));
        Assert.DoesNotContain("claude rules", WorkspaceInstructionsLoader.Load(child));
    }

    [Fact]
    public void ResolveFileName_WalkedUp_ReturnsFileName()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "claude rules");

        Assert.Equal("CLAUDE.md", WorkspaceInstructionsLoader.ResolveFileName(child));
    }

    [Fact]
    public void Load_FromAncestor_AddsSourceNote()
    {
        string child = Directory.CreateDirectory(Path.Combine(_dir, "child")).FullName;
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "parent rules");

        string loaded = WorkspaceInstructionsLoader.Load(child);

        Assert.Contains("父目录规矩", loaded);
        Assert.Contains("../AGENTS.md", loaded);
        Assert.Contains("parent rules", loaded);
    }

    [Fact]
    public void Load_FromCurrentDirectory_HasNoSourceNote()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "own rules");

        string loaded = WorkspaceInstructionsLoader.Load(_dir);

        Assert.DoesNotContain("父目录规矩", loaded);
        Assert.Equal("own rules", loaded);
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
