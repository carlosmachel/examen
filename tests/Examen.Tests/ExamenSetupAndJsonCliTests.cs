using System.Diagnostics;
using System.Text.Json;
using Examen.Cli;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Security;
using Examen.Mcp.Resources;
using Examen.Orchestrator.Application;

namespace Examen.Tests;

public sealed class ExamenSetupAndJsonCliTests : IDisposable
{
    private readonly string _tempRoot;

    public ExamenSetupAndJsonCliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-setup-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Setup_Greenfield_InitializesGit_BootstrapCommitOnly_AndPortableAssets()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "greenfield-app")).FullName;
        var unrelatedFile = Path.Combine(workspace, "notes.txt");
        await File.WriteAllTextAsync(unrelatedFile, "unrelated local scratch\n");

        var stateBase = Path.Combine(_tempRoot, "state-home");
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: stateBase);

        var outcome = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["all"],
            WithMcp = true
        });

        Assert.Equal("greenfield", outcome.Mode);
        Assert.True(outcome.GitInitializedBySetup);
        Assert.True(outcome.InitialCommitCreatedBySetup);
        Assert.True(Directory.Exists(Path.Combine(workspace, ".git")));
        Assert.True(await new GitRepositoryBootstrapper().HasHeadCommitAsync(workspace));

        var gitignore = await File.ReadAllTextAsync(Path.Combine(workspace, ".gitignore"));
        Assert.Contains(".env", gitignore, StringComparison.Ordinal);
        Assert.Contains(".env.local", gitignore, StringComparison.Ordinal);
        Assert.Contains(".examen.local.json", gitignore, StringComparison.Ordinal);
        Assert.DoesNotContain(".agents/", gitignore, StringComparison.Ordinal);
        Assert.DoesNotContain(".claude/", gitignore, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(workspace, "README.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/plugin.json")));
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/rules/AGENTS.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/skills/examen-cli/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/skills/examen-grill/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".claude/skills/examen-cli/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".claude/skills/examen-grill/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".opencode/skills/examen-cli/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".opencode/skills/examen-grill/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".github/copilot-instructions.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".github/skills/examen-cli/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".github/skills/examen-grill/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/mcp_config.json")));
        Assert.True(File.Exists(Path.Combine(workspace, ".mcp.json")));
        Assert.True(File.Exists(Path.Combine(workspace, ".opencode/opencode.json")));
        Assert.True(File.Exists(Path.Combine(workspace, ".github/mcp.json")));

        // Verify unrelated pre-existing file was NOT staged or committed in the bootstrap commit.
        var committedFiles = await RunGitStdoutAsync(workspace, "show", "--name-only", "--format=", "HEAD");
        Assert.Equal(
            [".gitignore", "README.md"],
            committedFiles.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .OrderBy(static path => path, StringComparer.Ordinal));
        Assert.Empty(await RunGitStdoutAsync(workspace, "diff", "--cached", "--name-only"));

        // Verify generated assets contain zero personal/workspace paths and clear workflow guidance.
        var skillContent = await File.ReadAllTextAsync(Path.Combine(workspace, ".agents/plugins/examen/skills/examen-cli/SKILL.md"));
        Assert.DoesNotContain(workspace, skillContent, StringComparison.Ordinal);
        Assert.DoesNotContain(_tempRoot, skillContent, StringComparison.Ordinal);
        Assert.Contains("WI-001", skillContent, StringComparison.Ordinal);
        Assert.Contains("examen grill", skillContent, StringComparison.Ordinal);
        Assert.Contains("examen run", skillContent, StringComparison.Ordinal);
        Assert.Contains("AwaitingSpecApproval", skillContent, StringComparison.Ordinal);
        Assert.Contains("AwaitingAcceptance", skillContent, StringComparison.Ordinal);
        Assert.Contains("Never edit Examen's isolated Git worktree manually", skillContent, StringComparison.Ordinal);

        var mcpConfig = await File.ReadAllTextAsync(Path.Combine(workspace, ".mcp.json"));
        using (var doc = JsonDocument.Parse(mcpConfig))
        {
            var server = doc.RootElement.GetProperty("mcpServers").GetProperty("examen");
            Assert.Equal("examen", server.GetProperty("command").GetString());
            var args = server.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["mcp"], args);
            Assert.False(server.TryGetProperty("env", out _));
        }
    }

    [Fact]
    public async Task Setup_Greenfield_ExistingGitRepoWithoutHead_CreatesBootstrapCommit()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "no-head-repo")).FullName;
        var bootstrapper = new GitRepositoryBootstrapper();
        await bootstrapper.InitializeRepositoryAsync(workspace);
        var stagedFile = Path.Combine(workspace, "staged-notes.txt");
        await File.WriteAllTextAsync(stagedFile, "preserve this staged file\n");
        _ = await RunGitStdoutAsync(workspace, "add", "staged-notes.txt");
        Assert.False(await bootstrapper.HasHeadCommitAsync(workspace));

        var service = new ProjectSetupService(_ => null, bootstrapper, Path.Combine(_tempRoot, "state-home"));
        var outcome = await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace });

        Assert.Equal("greenfield", outcome.Mode);
        Assert.False(outcome.GitInitializedBySetup);
        Assert.True(outcome.InitialCommitCreatedBySetup);
        Assert.True(await bootstrapper.HasHeadCommitAsync(workspace));

        var committedFiles = await RunGitStdoutAsync(workspace, "show", "--name-only", "--format=", "HEAD");
        Assert.Contains(".gitignore", committedFiles, StringComparison.Ordinal);
        Assert.Contains("README.md", committedFiles, StringComparison.Ordinal);
        Assert.DoesNotContain("staged-notes.txt", committedFiles, StringComparison.Ordinal);
        var stagedFiles = await RunGitStdoutAsync(workspace, "diff", "--cached", "--name-only");
        Assert.Contains("staged-notes.txt", stagedFiles, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Setup_AllGeneratedSkillsRequireConfirmationForEveryHumanDecision_AndStateAuthorizationLimitation()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "human-decision-skills")).FullName;
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));
        await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace, AgentTargets = ["all"] });

        string[] skillPaths =
        [
            ".agents/plugins/examen/skills/examen-cli/SKILL.md",
            ".agents/plugins/examen/skills/examen-grill/SKILL.md",
            ".claude/skills/examen-cli/SKILL.md",
            ".claude/skills/examen-grill/SKILL.md",
            ".opencode/skills/examen-cli/SKILL.md",
            ".opencode/skills/examen-grill/SKILL.md",
            ".github/skills/examen-cli/SKILL.md",
            ".github/skills/examen-grill/SKILL.md"
        ];
        string[] commands = ["approve-spec", "accept", "request-changes", "resume", "reopen-spec", "reject"];
        foreach (var skillPath in skillPaths)
        {
            var content = await File.ReadAllTextAsync(Path.Combine(workspace, skillPath));
            var confirmationRules = content.Split('\n')
                .Where(line => line.Contains("explicit human confirmation", StringComparison.Ordinal))
                .ToArray();
            foreach (var command in commands)
            {
                Assert.Contains(confirmationRules, line => line.Contains($"`{command}`", StringComparison.Ordinal));
            }

            Assert.Contains("behavioral convention, not a technical authorization check", content, StringComparison.Ordinal);
            Assert.Contains("not proof of human identity or approval", content, StringComparison.Ordinal);
            Assert.DoesNotContain(workspace, content, StringComparison.Ordinal);
            Assert.DoesNotContain(_tempRoot, content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Setup_GrillSkillsShareCanonicalMcpTemplateAndDiscoveryProtocol()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "grill-skills")).FullName;
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));
        await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace, AgentTargets = ["all"] });

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var canonical = await File.ReadAllTextAsync(Path.Combine(
            repoRoot, "src", "Examen.Orchestrator", "Application", "Guides", "grill-spec-template.md"));
        Assert.Equal(canonical, ExamenGuideTemplates.ReadGrillSpecTemplate());
        Assert.Equal(canonical, ExamenMcpResources.GetGrillSpecTemplate());
        Assert.DoesNotContain("examen_init` and stop", canonical, StringComparison.Ordinal);
        Assert.Contains("`examen_init` or CLI `examen init`", canonical, StringComparison.Ordinal);

        string[] roots = [".agents/plugins/examen", ".claude", ".opencode", ".github"];
        foreach (var root in roots)
        {
            var grill = await File.ReadAllTextAsync(Path.Combine(workspace, root, "skills/examen-grill/SKILL.md"));
            var cli = await File.ReadAllTextAsync(Path.Combine(workspace, root, "skills/examen-cli/SKILL.md"));
            Assert.Contains(canonical, grill, StringComparison.Ordinal);
            Assert.Contains("inspect the target repository read-only", grill, StringComparison.Ordinal);
            Assert.Contains("one short, atomic question per turn", grill, StringComparison.Ordinal);
            Assert.Contains("examen init --id <id> --title \"<title>\" --spec <rel> [--adr <rel>]", grill, StringComparison.Ordinal);
            Assert.Contains("including after `reopen-spec`", grill, StringComparison.Ordinal);
            Assert.Contains("revise its workspace Spec and optional ADR directly", grill, StringComparison.Ordinal);
            Assert.Contains("Stop at HITL Checkpoint 1", grill, StringComparison.Ordinal);
            Assert.Contains("`examen-grill` skill", cli, StringComparison.Ordinal);
            Assert.Contains("standalone terminal commands for direct human use", cli, StringComparison.Ordinal);
        }

        using var plugin = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace, ".agents/plugins/examen/plugin.json")));
        var skills = plugin.RootElement.GetProperty("skills").EnumerateArray().Select(static item => item.GetString()!).ToArray();
        Assert.Equal(["skills/examen-cli", "skills/examen-grill"], skills);
        var instructions = await File.ReadAllTextAsync(Path.Combine(workspace, ".github/copilot-instructions.md"));
        Assert.Contains(".github/skills/examen-cli/SKILL.md", instructions, StringComparison.Ordinal);
        Assert.Contains(".github/skills/examen-grill/SKILL.md", instructions, StringComparison.Ordinal);
        var rules = await File.ReadAllTextAsync(Path.Combine(workspace, ".agents/plugins/examen/rules/AGENTS.md"));
        Assert.Contains("`examen-cli`", rules, StringComparison.Ordinal);
        Assert.Contains("`examen-grill`", rules, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Setup_Brownfield_DoesNotCommitOrAlterExistingFiles_AndDetectsStack()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "brownfield-python")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "pyproject.toml"), "[project]\nname = \"demo\"\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "app.py"), "print('ok')\n");

        var bootstrapper = new GitRepositoryBootstrapper();
        await bootstrapper.InitializeRepositoryAsync(workspace);
        Assert.True(await bootstrapper.StageAndCommitBootstrapFilesAsync(
            workspace,
            ["pyproject.toml", "app.py"],
            "initial commit"));

        var initialHead = (await RunGitStdoutAsync(workspace, "rev-parse", "HEAD")).Trim();
        var service = new ProjectSetupService(_ => null, bootstrapper, Path.Combine(_tempRoot, "state-home"));

        var outcome = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["claude"]
        });

        Assert.Equal("brownfield", outcome.Mode);
        Assert.False(outcome.GitInitializedBySetup);
        Assert.False(outcome.InitialCommitCreatedBySetup);
        Assert.Equal("python", outcome.DetectedStack);
        Assert.Contains("dotnet", outcome.VerificationNote, StringComparison.Ordinal);

        var currentHead = (await RunGitStdoutAsync(workspace, "rev-parse", "HEAD")).Trim();
        Assert.Equal(initialHead, currentHead);
        Assert.Equal("print('ok')\n", await File.ReadAllTextAsync(Path.Combine(workspace, "app.py")));
        Assert.False(File.Exists(Path.Combine(workspace, ".gitignore")));
        Assert.False(Directory.Exists(Path.Combine(workspace, ".agents")));
        Assert.True(File.Exists(Path.Combine(workspace, ".claude/skills/examen-cli/SKILL.md")));
    }

    [Theory]
    [InlineData("Demo.csproj", null, "dotnet")]
    [InlineData("requirements.txt", null, "python")]
    [InlineData("go.mod", null, "go")]
    [InlineData("Cargo.toml", null, "rust")]
    [InlineData("package.json", null, "node")]
    [InlineData("README.md", "rust", "rust")]
    public async Task Setup_DetectsProjectStacksAndExplicitOverride(
        string markerFile,
        string? explicitStack,
        string expectedStack)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, $"stack-{Guid.NewGuid():N}")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, markerFile), "placeholder\n");

        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));
        var outcome = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["agy"],
            ExplicitStack = explicitStack
        });

        Assert.Equal(expectedStack, outcome.DetectedStack);
        Assert.True(File.Exists(Path.Combine(workspace, ".agents/plugins/examen/plugin.json")));
        Assert.False(Directory.Exists(Path.Combine(workspace, ".claude")));
    }

    [Theory]
    [InlineData("Demo.csproj", null, "dotnet", "bin/", "obj/")]
    [InlineData("requirements.txt", null, "python", "__pycache__/", ".venv/")]
    [InlineData("package.json", null, "node", "node_modules/", null)]
    [InlineData("Cargo.toml", null, "rust", "target/", null)]
    [InlineData("go.mod", null, "go", null, null)]
    [InlineData("README.md", null, "unknown", null, null)]
    public async Task Setup_GreenfieldGitIgnoreIncludesStackEntriesWithoutIgnoringAgentAssets(
        string markerFile,
        string? explicitStack,
        string expectedStack,
        string? firstStackEntry,
        string? secondStackEntry)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, $"ignore-{Guid.NewGuid():N}")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, markerFile), "marker\n");
        var service = new ProjectSetupService(
            _ => null,
            defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));

        var outcome = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["all"],
            ExplicitStack = explicitStack
        });

        Assert.Equal(expectedStack, outcome.DetectedStack);
        var lines = (await File.ReadAllLinesAsync(Path.Combine(workspace, ".gitignore")))
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        Assert.Contains(".env", lines);
        Assert.Contains(".env.local", lines);
        Assert.Contains(".examen.local.json", lines);
        Assert.DoesNotContain(".agents/", lines);
        Assert.DoesNotContain(".claude/", lines);
        if (firstStackEntry is not null)
        {
            Assert.Contains(firstStackEntry, lines);
        }

        if (secondStackEntry is not null)
        {
            Assert.Contains(secondStackEntry, lines);
        }

        if (expectedStack is "go" or "unknown")
        {
            Assert.Equal(
                [".env", ".env.local", ".examen.local.json"],
                lines.OrderBy(static line => line, StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task Setup_GreenfieldGitIgnorePreservesExistingEntriesAndDoesNotDuplicateStackEntries()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ignore-idempotent")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "package.json"), "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(workspace, ".gitignore"),
            ".env\nnode_modules/\ncustom-entry\n");
        var service = new ProjectSetupService(
            _ => null,
            defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));

        await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace, AgentTargets = ["agy"] });

        var lines = await File.ReadAllLinesAsync(Path.Combine(workspace, ".gitignore"));
        Assert.Equal(1, lines.Count(static line => line == "node_modules/"));
        Assert.Equal(1, lines.Count(static line => line == ".env"));
        Assert.Contains("custom-entry", lines);
        Assert.Contains(".env.local", lines);
        Assert.Contains(".examen.local.json", lines);
        Assert.DoesNotContain(".agents/", lines);
        Assert.DoesNotContain(".claude/", lines);
    }

    [Fact]
    public async Task Setup_UsesDisjointExamenStateDirWhenDefaultHomeBasedStateWouldCollide()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "sandbox-setup")).FullName;
        var configuredStateDir = Path.Combine(_tempRoot, "external-state");
        string? ReadEnvironment(string name) =>
            name == WorkspaceDefaultsResolver.StateDirEnvVar ? configuredStateDir : null;
        var service = new ProjectSetupService(
            ReadEnvironment,
            defaultStateBaseOverride: workspace);

        var outcome = await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace, AgentTargets = ["agy"] });

        Assert.Equal(Path.GetFullPath(configuredStateDir), outcome.DefaultStateDir);
    }

    [Fact]
    public async Task Setup_DefaultStateCollisionExplainsSandboxAndOverride()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "sandbox-collision")).FullName;
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: workspace);

        var exception = await Assert.ThrowsAsync<ControlDataPlaneViolationException>(
            () => service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace }));

        Assert.Contains("must not be inside Data Plane", exception.Message, StringComparison.Ordinal);
        Assert.Contains("user home/profile directory", exception.Message, StringComparison.Ordinal);
        Assert.Contains("sandbox", exception.Message, StringComparison.Ordinal);
        Assert.Contains("HOME", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--state-dir <dir>", exception.Message, StringComparison.Ordinal);
        Assert.Contains("EXAMEN_STATE_DIR", exception.Message, StringComparison.Ordinal);
        Assert.Contains("outside the workspace", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Setup_StackDetectionRejectsMarkerSymlinkOutsideWorkspace()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "symlink-workspace")).FullName;
        var outsideDirectory = Directory.CreateDirectory(Path.Combine(_tempRoot, "outside")).FullName;
        var outsideMarker = Path.Combine(outsideDirectory, "Project.csproj");
        await File.WriteAllTextAsync(outsideMarker, "<Project />\n");
        File.CreateSymbolicLink(Path.Combine(workspace, "External.csproj"), outsideMarker);

        var service = new ProjectSetupService(
            _ => null,
            defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));

        await Assert.ThrowsAsync<PathTraversalException>(() => service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["claude"]
        }));

        Assert.False(Directory.Exists(Path.Combine(workspace, ".git")));
    }

    [Theory]
    [InlineData("agy", ".agents/plugins/examen")]
    [InlineData("claude", ".claude")]
    [InlineData("opencode", ".opencode")]
    [InlineData("github-copilot", ".github")]
    public async Task Setup_IndividualProfileGeneratesOnlyItsOwnedAssets(string target, string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, $"profile-{target}")).FullName;
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));

        await service.SetupAsync(new ProjectSetupRequest { WorkspacePath = workspace, AgentTargets = [target] });

        Assert.True(File.Exists(Path.Combine(workspace, root, "skills/examen-cli/SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, root, "skills/examen-grill/SKILL.md")));
        Assert.False(File.Exists(Path.Combine(workspace, ".mcp.json")));
        Assert.False(File.Exists(Path.Combine(workspace, "opencode.json")));
        Assert.False(File.Exists(Path.Combine(workspace, ".opencode/opencode.json")));
        Assert.False(File.Exists(Path.Combine(workspace, ".github/mcp.json")));
        Assert.Equal(target == "agy", File.Exists(Path.Combine(workspace, ".agents/plugins/examen/plugin.json")));
        Assert.Equal(target == "claude", File.Exists(Path.Combine(workspace, ".claude/skills/examen-cli/SKILL.md")));
        Assert.Equal(target == "opencode", File.Exists(Path.Combine(workspace, ".opencode/skills/examen-cli/SKILL.md")));
        Assert.Equal(target == "github-copilot", File.Exists(Path.Combine(workspace, ".github/copilot-instructions.md")));
    }

    [Fact]
    public async Task Cli_SetupDefaultsToAllAndDeduplicatesRepeatedCaseInsensitiveTargets()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "profile-selection")).FullName;
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null, getCurrentDirectory: () => workspace);

        var (defaultCode, defaultOutput, defaultError) = await InvokeAsync(app, "setup", "--workspace", workspace, "--json");

        Assert.Equal(CliExitCodes.Success, defaultCode);
        Assert.Equal(string.Empty, defaultError);
        Assert.Contains(".agents/plugins/examen/plugin.json", defaultOutput, StringComparison.Ordinal);
        Assert.Contains(".claude/skills/examen-cli/SKILL.md", defaultOutput, StringComparison.Ordinal);
        Assert.Contains(".opencode/skills/examen-cli/SKILL.md", defaultOutput, StringComparison.Ordinal);
        Assert.Contains(".github/copilot-instructions.md", defaultOutput, StringComparison.Ordinal);

        var targetWorkspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "repeated-profile-selection")).FullName;
        var targetApp = TestCliApp.Create(getEnvironmentVariable: _ => null, getCurrentDirectory: () => targetWorkspace);
        var (code, output, error) = await InvokeAsync(
            targetApp,
            "setup", "--workspace", targetWorkspace,
            "--agent", "OpenCode", "--agent", "github-copilot", "--agent", "opencode",
            "--json");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(string.Empty, error);
        Assert.Contains(".opencode/skills/examen-cli/SKILL.md", output, StringComparison.Ordinal);
        Assert.Contains(".github/copilot-instructions.md", output, StringComparison.Ordinal);
        Assert.DoesNotContain(".agents/plugins/examen/plugin.json", output, StringComparison.Ordinal);
        Assert.DoesNotContain(".claude/skills/examen-cli/SKILL.md", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mystery-client", false)]
    [InlineData("all", true)]
    public async Task Cli_SetupRejectsUnknownProfilesAndAllCombinedWithExplicitTargets(string target, bool combineWithTarget)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, $"invalid-profile-{Guid.NewGuid():N}")).FullName;
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null, getCurrentDirectory: () => workspace);
        var args = new List<string> { "setup", "--workspace", workspace, "--agent", target };
        if (combineWithTarget)
        {
            args.AddRange(["--agent", "claude"]);
        }

        var (code, output, error) = await InvokeAsync(app, [.. args]);

        Assert.Equal(CliExitCodes.UsageError, code);
        var message = output + error;
        Assert.Contains(combineWithTarget ? "cannot be combined" : "Unsupported --agent", message, StringComparison.Ordinal);
        Assert.Contains(combineWithTarget ? "Use '--agent all' alone" : "github-copilot", message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(workspace, ".git")));
    }

    [Fact]
    public async Task Setup_RespectsForceFlag_WhenFilesAlreadyExist()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "force-check")).FullName;
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(_tempRoot, "state-home"));

        var first = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["claude"],
            WithMcp = true
        });
        Assert.Contains(".claude/skills/examen-cli/SKILL.md", first.CreatedFiles);
        Assert.Contains(".mcp.json", first.CreatedFiles);

        var skillPath = Path.Combine(workspace, ".claude/skills/examen-cli/SKILL.md");
        await File.WriteAllTextAsync(skillPath, "custom team content\n");

        var second = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["claude"],
            WithMcp = true,
            Force = false
        });
        Assert.Contains(".claude/skills/examen-cli/SKILL.md", second.SkippedFiles);
        Assert.Contains(".mcp.json", second.SkippedFiles);
        Assert.Equal("custom team content\n", await File.ReadAllTextAsync(skillPath));

        var third = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = ["claude"],
            WithMcp = true,
            Force = true
        });
        Assert.Contains(".claude/skills/examen-cli/SKILL.md", third.UpdatedFiles);
        Assert.Contains(".mcp.json", third.SkippedFiles);
        Assert.Contains("Examen CLI Workflow Skill", await File.ReadAllTextAsync(skillPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_Setup_HumanSummaryReportsGitActionsForThisInvocation()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "cli-setup-summary")).FullName;
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null, getCurrentDirectory: () => workspace);

        var (exitCode, stdout, stderr) = await InvokeAsync(app, "setup", "--workspace", workspace);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("Git actions by this setup: initialized=True, initial commit created=True", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_Setup_Json_And_LlmPreflight_NeverLeaksSecretValues()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "cli-setup-json")).FullName;
        const string secretKey = "sk-super-secret-value-12345";

        var env = new Dictionary<string, string?>
        {
            ["EXAMEN_LLM_PROVIDER"] = "openai",
            ["EXAMEN_LLM_MODEL"] = "gpt-5",
            ["EXAMEN_LLM_API_KEY"] = secretKey
        };

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            getCurrentDirectory: () => workspace);

        var (exitCode, stdout, stderr) = await InvokeAsync(
            app,
            "setup", "--workspace", workspace, "--with-mcp", "--json");

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.DoesNotContain(secretKey, stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-5", stdout, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal("greenfield", root.GetProperty("mode").GetString());
        Assert.True(root.GetProperty("gitInitializedBySetup").GetBoolean());
        Assert.True(root.GetProperty("initialCommitCreatedBySetup").GetBoolean());
        Assert.False(root.TryGetProperty("gitInitialized", out _));
        Assert.False(root.TryGetProperty("initialCommitCreated", out _));

        var preflight = root.GetProperty("llmPreflight");
        Assert.Equal("configured", preflight.GetProperty("provider").GetString());
        Assert.Equal("configured", preflight.GetProperty("model").GetString());
        Assert.Equal("configured", preflight.GetProperty("auth").GetString());
        Assert.True(preflight.GetProperty("ready").GetBoolean());

        var (repeatCode, repeatOutput, repeatError) = await InvokeAsync(app, "setup", "--workspace", workspace, "--json");
        Assert.Equal(CliExitCodes.Success, repeatCode);
        Assert.Equal(string.Empty, repeatError);
        using var repeatDoc = JsonDocument.Parse(repeatOutput);
        var repeatRoot = repeatDoc.RootElement;
        Assert.Equal("brownfield", repeatRoot.GetProperty("mode").GetString());
        Assert.False(repeatRoot.GetProperty("gitInitializedBySetup").GetBoolean());
        Assert.False(repeatRoot.GetProperty("initialCommitCreatedBySetup").GetBoolean());
        Assert.False(repeatRoot.TryGetProperty("gitInitialized", out _));
        Assert.False(repeatRoot.TryGetProperty("initialCommitCreated", out _));
        Assert.True(Directory.Exists(Path.Combine(workspace, ".git")));
        Assert.True(await new GitRepositoryBootstrapper().HasHeadCommitAsync(workspace));

        var (summaryCode, summary, summaryError) = await InvokeAsync(app, "setup", "--workspace", workspace);
        Assert.Equal(CliExitCodes.Success, summaryCode);
        Assert.Equal(string.Empty, summaryError);
        Assert.Contains("Git actions by this setup: initialized=False, initial commit created=False", summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    public async Task Cli_VersionFlags_ReturnSuccessAndNonEmptyVersion(string flag)
    {
        var app = TestCliApp.Create();
        var (exitCode, stdout, stderr) = await InvokeAsync(app, flag);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.False(string.IsNullOrWhiteSpace(stdout));
    }

    [Fact]
    public async Task Cli_Help_ExplainsEnvironmentVariablesAreFallbacksForExplicitPaths()
    {
        var app = TestCliApp.Create();
        var (exitCode, stdout, stderr) = await InvokeAsync(app, "--help");

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("--agent agy|claude|opencode|github-copilot|all", stdout, StringComparison.Ordinal);
        Assert.Contains("--agent is repeatable; defaults to all built-in profiles", stdout, StringComparison.Ordinal);
        Assert.Contains("--workspace > EXAMEN_WORKSPACE > upward .git walk", stdout, StringComparison.Ordinal);
        Assert.Contains("--state-dir > EXAMEN_STATE_DIR >", stdout, StringComparison.Ordinal);
        Assert.Equal(2, stdout.Split("Standalone terminal mode for direct human use without a host agent.", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task UnifiedBinary_DispatchesMcpWithPureJsonRpcStdout_AndHandlesVersion()
    {
        var assemblyPath = typeof(ExamenCliApp).Assembly.Location;
        Assert.True(File.Exists(assemblyPath), $"Expected CLI assembly at '{assemblyPath}'.");

        var versionResult = await RunDotNetToolAsync(assemblyPath, ["--version"], stdinLines: []);
        Assert.Equal(0, versionResult.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(versionResult.Stdout));

        const string initializeRequest =
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"adr019-test","version":"1.0.0"}}}""";
        const string initializedNotification =
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        const string toolsListRequest =
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";

        var mcpLines = await RunMcpHandshakeAsync(
            assemblyPath,
            initializeRequest,
            initializedNotification,
            toolsListRequest);

        Assert.Equal(2, mcpLines.Count);

        using var initDoc = JsonDocument.Parse(mcpLines[0]);
        Assert.Equal("Examen", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        using var toolsDoc = JsonDocument.Parse(mcpLines[1]);
        var toolNames = toolsDoc.RootElement
            .GetProperty("result")
            .GetProperty("tools")
            .EnumerateArray()
            .Select(static tool => tool.GetProperty("name").GetString())
            .ToArray();

        Assert.Contains("examen_init", toolNames);
        Assert.Contains("examen_run", toolNames);
        Assert.Contains("examen_status", toolNames);
        Assert.Contains("examen_diff", toolNames);
        Assert.Contains("examen_accept", toolNames);
    }

    private static async Task<List<string>> RunMcpHandshakeAsync(
        string assemblyPath,
        string initializeRequest,
        string initializedNotification,
        string toolsListRequest)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(assemblyPath);
        startInfo.ArgumentList.Add("mcp");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet child process.");

        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await process.StandardInput.WriteLineAsync(initializeRequest.AsMemory(), timeoutCts.Token);
        await process.StandardInput.FlushAsync(timeoutCts.Token);
        var initResponse = await process.StandardOutput.ReadLineAsync(timeoutCts.Token);
        if (string.IsNullOrWhiteSpace(initResponse))
        {
            var err = await WaitStderrAsync(process, stderrTask);
            Assert.Fail($"Expected JSON-RPC initialize response; stderr: {err}");
        }

        await process.StandardInput.WriteLineAsync(initializedNotification.AsMemory(), timeoutCts.Token);
        await process.StandardInput.WriteLineAsync(toolsListRequest.AsMemory(), timeoutCts.Token);
        await process.StandardInput.FlushAsync(timeoutCts.Token);
        var toolsResponse = await process.StandardOutput.ReadLineAsync(timeoutCts.Token);
        Assert.False(string.IsNullOrWhiteSpace(toolsResponse), "Expected JSON-RPC tools/list response.");

        process.StandardInput.Close();
        var trailingStdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        await process.WaitForExitAsync(timeoutCts.Token);
        await stderrTask;

        Assert.Equal(0, process.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(trailingStdout), $"Unexpected extra stdout after MCP responses: {trailingStdout}");

        return [initResponse, toolsResponse];
    }

    private static async Task<string> WaitStderrAsync(Process process, Task<string> stderrTask)
    {
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        return await stderrTask;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        ExamenCliApp app,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await app.RunAsync(args, stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task<string> RunGitStdoutAsync(string workingDirectory, params string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return stdout;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDotNetToolAsync(
        string assemblyPath,
        string[] appArgs,
        string[] stdinLines)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var arg in appArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet child process.");

        foreach (var line in stdinLines)
        {
            await process.StandardInput.WriteLineAsync(line);
        }
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeoutCts.Token);
        await Task.WhenAll(stdoutTask, stderrTask);

        return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
