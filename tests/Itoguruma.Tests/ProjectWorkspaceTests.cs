using Itoguruma.Core;
using Xunit;

namespace Itoguruma.Tests;

public sealed class ProjectWorkspaceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "itoguruma-workspace-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void FindProjectId_WhenInsideRepositorySubdirectory_ReturnsLowercaseRepositoryName()
    {
        var repository = CreateRepository("AI_prompt");
        var nested = Directory.CreateDirectory(Path.Combine(repository, "docs", "notes")).FullName;

        Assert.Equal("ai_prompt", ProjectWorkspace.FindProjectId(nested));
    }

    [Fact]
    public void FindProjectId_WhenInsideWorktree_ReturnsMainRepositoryName()
    {
        var repository = CreateRepository("Itoguruma");
        var worktreeGitDirectory = Directory.CreateDirectory(Path.Combine(repository, ".git", "worktrees", "feature-x")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(_directory, "worktrees", "feature-x")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + worktreeGitDirectory + "\n");

        Assert.Equal("itoguruma", ProjectWorkspace.FindProjectId(worktree));
    }

    [Fact]
    public void FindProjectId_WhenRepositoryNameIsNotValidProjectId_ReturnsNull()
    {
        var repository = CreateRepository("my-repo");

        Assert.Null(ProjectWorkspace.FindProjectId(repository));
    }

    [Fact]
    public void FindProjectId_WhenOutsideRepository_ReturnsNull()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_directory, "plain", "child")).FullName;

        // テスト用一時ディレクトリの上位にGitリポジトリがない前提です。
        Assert.Null(ProjectWorkspace.FindProjectId(plain));
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("CLAUDE.md")]
    public void FindProjectId_WhenOutsideRepositoryInProjectRoot_ReturnsLowercaseDirectoryName(string marker)
    {
        // 共有CR領域（CRs）のように、Gitリポジトリではないプロジェクトのルートです。
        var projectRoot = Directory.CreateDirectory(Path.Combine(_directory, "plain", "CRs")).FullName;
        File.WriteAllText(Path.Combine(projectRoot, marker), "# rules");

        Assert.Equal("crs", ProjectWorkspace.FindProjectId(projectRoot));
    }

    [Fact]
    public void FindProjectId_WhenOutsideRepositoryBelowProjectRoot_ReturnsNull()
    {
        var projectRoot = Directory.CreateDirectory(Path.Combine(_directory, "plain", "CRs")).FullName;
        File.WriteAllText(Path.Combine(projectRoot, "AGENTS.md"), "# rules");
        var targetInbox = Directory.CreateDirectory(Path.Combine(projectRoot, "inbox", "Githubie")).FullName;

        // 上位ディレクトリをたどらず、宛先プロジェクト名のフォルダでも別プロジェクトの受信箱を選びません。
        Assert.Null(ProjectWorkspace.FindProjectId(targetInbox));
    }

    [Fact]
    public void FindProjectId_WhenInsideRepositoryDirectoryWithAgentInstructions_ReturnsRepositoryName()
    {
        var repository = CreateRepository("Moyai");
        var nested = Directory.CreateDirectory(Path.Combine(repository, "Tools")).FullName;
        File.WriteAllText(Path.Combine(nested, "AGENTS.md"), "# rules");

        Assert.Equal("moyai", ProjectWorkspace.FindProjectId(nested));
    }

    private string CreateRepository(string name)
    {
        var repository = Directory.CreateDirectory(Path.Combine(_directory, name)).FullName;
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        return repository;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
