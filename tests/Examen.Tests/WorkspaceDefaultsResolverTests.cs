using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Infrastructure.Git;
using Examen.Orchestrator.Application;

namespace Examen.Tests;

public sealed class WorkspaceDefaultsResolverTests : IDisposable
{
    private readonly string _tempRoot;

    public WorkspaceDefaultsResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-defaults-tests-{Guid.NewGuid():N}");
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
    public void ResolveWorkspacePath_RespectsPrecedence_ExplicitOverEnvOverUpwardGitWalk()
    {
        var explicitRepo = Directory.CreateDirectory(Path.Combine(_tempRoot, "explicit-repo")).FullName;
        var envRepo = Directory.CreateDirectory(Path.Combine(_tempRoot, "env-repo")).FullName;
        var cwdRepo = Directory.CreateDirectory(Path.Combine(_tempRoot, "cwd-repo")).FullName;
        Directory.CreateDirectory(Path.Combine(cwdRepo, ".git"));
        var nestedDir = Directory.CreateDirectory(Path.Combine(cwdRepo, "src", "nested")).FullName;

        var env = new Dictionary<string, string?>
        {
            [WorkspaceDefaultsResolver.WorkspaceEnvVar] = envRepo
        };
        string? ReadEnv(string key) => env.TryGetValue(key, out var v) ? v : null;

        Assert.Equal(
            explicitRepo,
            WorkspaceDefaultsResolver.ResolveWorkspacePath(explicitRepo, nestedDir, ReadEnv));

        Assert.Equal(
            envRepo,
            WorkspaceDefaultsResolver.ResolveWorkspacePath(null, nestedDir, ReadEnv));

        Assert.Equal(
            cwdRepo,
            WorkspaceDefaultsResolver.ResolveWorkspacePath(null, nestedDir, _ => null));
    }

    [Fact]
    public void TryFindGitRepositoryRoot_SupportsGitWorktreeMarkerFile()
    {
        var worktreeRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "wt-repo")).FullName;
        File.WriteAllText(Path.Combine(worktreeRoot, ".git"), "gitdir: /tmp/some/git/worktree\n");
        var subDir = Directory.CreateDirectory(Path.Combine(worktreeRoot, "packages", "api")).FullName;

        var found = WorkspaceDefaultsResolver.TryFindGitRepositoryRoot(subDir);

        Assert.Equal(worktreeRoot, found);
    }

    [Fact]
    public void ResolveWorkspacePath_WhenNoGitRepoFound_ThrowsActionableValidationException()
    {
        var nonGitDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "plain-folder")).FullName;

        var ex = Assert.Throws<ExamenInputValidationException>(
            () => WorkspaceDefaultsResolver.ResolveWorkspacePath(null, nonGitDir, _ => null));

        Assert.Contains("--workspace", ex.Message, StringComparison.Ordinal);
        Assert.Contains("examen setup", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputeDefaultStateDir_UsesSanitizedRepoNameAndSha256Prefix12()
    {
        var repoDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "My Sample.Repo!")).FullName;
        var stateBase = Path.Combine(_tempRoot, "state-home");

        var resolved = WorkspaceDefaultsResolver.ComputeDefaultStateDir(repoDir, stateBase);

        var canonical = ControlDataPlaneGuard.ResolveCanonicalPath(repoDir);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..12];
        var folderName = Path.GetFileName(resolved);

        Assert.StartsWith(Path.Combine(Path.GetFullPath(stateBase), "states") + Path.DirectorySeparatorChar, resolved);
        Assert.Equal($"my-sample-repo-{expectedHash}", folderName);
        Assert.Matches(new Regex(@"^my-sample-repo-[0-9a-f]{12}$"), folderName);
    }

    [Fact]
    public void GetDefaultStateBaseDirectory_MatchesPlatformConvention()
    {
        var baseDir = WorkspaceDefaultsResolver.GetDefaultStateBaseDirectory();

        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith(Path.Combine("examen"), baseDir, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.EndsWith(".examen", baseDir, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ResolvePlanes_RejectsControlDataPlaneOverlap_EvenWithDefaults()
    {
        var repoDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "overlap-repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        var stateInsideRepo = Path.Combine(repoDir, "state-home");

        var env = new Dictionary<string, string?>
        {
            [WorkspaceDefaultsResolver.StateDirEnvVar] = stateInsideRepo
        };

        var configuredStateException = Assert.Throws<ControlDataPlaneViolationException>(
            () => WorkspaceDefaultsResolver.ResolvePlanes(
                null,
                null,
                repoDir,
                key => env.TryGetValue(key, out var v) ? v : null));
        Assert.DoesNotContain("HOME", configuredStateException.Message, StringComparison.Ordinal);

        var defaultStateException = Assert.Throws<ControlDataPlaneViolationException>(
            () => WorkspaceDefaultsResolver.ResolvePlanes(
                null,
                null,
                repoDir,
                _ => null,
                defaultStateBaseOverride: repoDir));
        AssertDefaultStateCollisionHint(defaultStateException);
    }

    [Fact]
    public void ResolverMethods_DefaultStateCollisionsIncludeSandboxGuidance()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "default-collision")).FullName;
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Action[] expectedMessageChecks =
        [
            () => AssertDefaultStateCollisionHint(Assert.Throws<ControlDataPlaneViolationException>(
                () => WorkspaceDefaultsResolver.ResolvePlanes(
                    workspace, null, workspace, _ => null, defaultStateBaseOverride: workspace))),
            () => AssertDefaultStateCollisionHint(Assert.Throws<ControlDataPlaneViolationException>(
                () => WorkspaceDefaultsResolver.ResolveExistingWorkspacePlanes(
                    workspace, null, workspace, _ => null, defaultStateBaseOverride: workspace))),
            () => AssertDefaultStateCollisionHint(Assert.Throws<ControlDataPlaneViolationException>(
                () => WorkspaceDefaultsResolver.ResolveStateDir(
                    null, workspace, workspace, _ => null, defaultStateBaseOverride: workspace)))
        ];

        foreach (var assertMessage in expectedMessageChecks)
        {
            assertMessage();
        }
    }

    [Fact]
    public void ResolverMethods_ExplicitAndEnvironmentStateCollisionsDoNotClaimHomeOrigin()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "configured-collision")).FullName;
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        var nestedStateDir = Path.Combine(workspace, "state");
        string? ReadEnvironment(string name) =>
            name == WorkspaceDefaultsResolver.StateDirEnvVar ? nestedStateDir : null;

        var explicitException = Assert.Throws<ControlDataPlaneViolationException>(
            () => WorkspaceDefaultsResolver.ResolvePlanes(
                workspace, nestedStateDir, workspace, _ => null));
        var existingWorkspaceException = Assert.Throws<ControlDataPlaneViolationException>(
            () => WorkspaceDefaultsResolver.ResolveExistingWorkspacePlanes(
                workspace, null, workspace, ReadEnvironment));
        var stateDirException = Assert.Throws<ControlDataPlaneViolationException>(
            () => WorkspaceDefaultsResolver.ResolveStateDir(
                null, workspace, workspace, ReadEnvironment));

        AssertCleanConfiguredStateCollision(explicitException);
        AssertCleanConfiguredStateCollision(existingWorkspaceException);
        AssertCleanConfiguredStateCollision(stateDirException);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ResolvePlanes_RejectsIntermediateSymlinkOverlap(bool linkInWorkspace, bool reverse, bool exists)
    {
        var root = Directory.CreateDirectory(Path.Combine(_tempRoot, "project")).FullName;
        var nested = Path.Combine(root, "nested", "child");
        if (exists)
        {
            Directory.CreateDirectory(nested);
        }

        var alias = Path.Combine(_tempRoot, "alias");
        if (!TryCreateSymlink(alias, _tempRoot))
        {
            return;
        }

        var aliasRoot = Path.Combine(alias, "project");
        var workspace = reverse ? nested : root;
        var state = reverse ? root : nested;
        if (linkInWorkspace)
        {
            workspace = reverse ? Path.Combine(aliasRoot, "nested", "child") : aliasRoot;
        }
        else
        {
            state = reverse ? aliasRoot : Path.Combine(aliasRoot, "nested", "child");
        }

        Assert.Throws<ControlDataPlaneViolationException>(
            () => ControlDataPlaneGuard.ValidateAndResolve(workspace, state));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalPaths_ResolveIntermediateLinksForSeparatedPlanesAndIdentity(bool exists)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "project", "repo")).FullName;
        var state = Path.Combine(_tempRoot, "separate", "state");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        if (exists)
        {
            Directory.CreateDirectory(state);
        }

        var alias = Path.Combine(_tempRoot, "alias");
        if (!TryCreateSymlink(alias, _tempRoot))
        {
            return;
        }

        var aliasWorkspace = Path.Combine(alias, "project", "repo");
        var aliasState = Path.Combine(alias, "separate", "state");
        _ = ControlDataPlaneGuard.ValidateAndResolve(aliasWorkspace, aliasState);
        Assert.Equal(ControlDataPlaneGuard.ResolveCanonicalPath(workspace), ControlDataPlaneGuard.ResolveCanonicalPath(aliasWorkspace));
        Assert.Equal(ControlDataPlaneGuard.ResolveCanonicalStateRoot(state), ControlDataPlaneGuard.ResolveCanonicalStateRoot(aliasState));
        Assert.Equal(
            WorkspaceDefaultsResolver.ComputeDefaultStateDir(workspace, _tempRoot),
            WorkspaceDefaultsResolver.ComputeDefaultStateDir(aliasWorkspace, _tempRoot));
    }

    [Fact]
    public void CanonicalPaths_RejectDanglingIntermediateSymlink()
    {
        var alias = Path.Combine(_tempRoot, "dangling");
        if (!TryCreateSymlink(alias, Path.Combine(_tempRoot, "missing")))
        {
            return;
        }

        Assert.Throws<ControlDataPlaneViolationException>(
            () => ControlDataPlaneGuard.ResolveCanonicalStateRoot(Path.Combine(alias, "child")));
    }

    [Fact]
    public void CanonicalPaths_ResolveRelativeLinkTargetsAfterIntermediateLinks()
    {
        var other = Directory.CreateDirectory(Path.Combine(_tempRoot, "other")).FullName;
        var deep = Directory.CreateDirectory(Path.Combine(other, "deep")).FullName;
        var actual = Directory.CreateDirectory(Path.Combine(other, "actual", "nested")).FullName;
        var redirect = Path.Combine(_tempRoot, "redirect");
        var alias = Path.Combine(_tempRoot, "alias");
        if (!TryCreateSymlink(redirect, deep) || !TryCreateSymlink(alias, Path.Combine("redirect", "..", "actual")))
        {
            return;
        }

        var aliasedPath = Path.Combine(alias, "nested");
        Assert.True(Directory.Exists(aliasedPath));
        Assert.Equal(ControlDataPlaneGuard.ResolveCanonicalPath(actual), ControlDataPlaneGuard.ResolveCanonicalPath(aliasedPath));
        Assert.Throws<ControlDataPlaneViolationException>(
            () => ControlDataPlaneGuard.ValidateAndResolve(other, aliasedPath));
    }

    [Fact]
    public void CanonicalPaths_RejectSymlinkCycles()
    {
        var first = Path.Combine(_tempRoot, "first");
        var second = Path.Combine(_tempRoot, "second");
        if (!TryCreateSymlink(first, second) || !TryCreateSymlink(second, first))
        {
            return;
        }

        Assert.Throws<ControlDataPlaneViolationException>(
            () => ControlDataPlaneGuard.ResolveCanonicalStateRoot(Path.Combine(first, "nested")));
    }

    private static bool TryCreateSymlink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            return false;
        }
    }

    private static void AssertDefaultStateCollisionHint(ControlDataPlaneViolationException exception)
    {
        Assert.Contains("must not be inside Data Plane", exception.Message, StringComparison.Ordinal);
        Assert.Contains("user home/profile directory", exception.Message, StringComparison.Ordinal);
        Assert.Contains("sandbox", exception.Message, StringComparison.Ordinal);
        Assert.Contains("HOME", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--state-dir <dir>", exception.Message, StringComparison.Ordinal);
        Assert.Contains("EXAMEN_STATE_DIR", exception.Message, StringComparison.Ordinal);
        Assert.Contains("outside the workspace", exception.Message, StringComparison.Ordinal);
    }

    private static void AssertCleanConfiguredStateCollision(ControlDataPlaneViolationException exception)
    {
        Assert.Contains("must not be inside Data Plane", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HOME", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("EXAMEN_STATE_DIR", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveStateDir_RespectsPrecedence_ExplicitOverEnvOverDefault()
    {
        var repoDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "state-precedence")).FullName;
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        var explicitState = Path.Combine(_tempRoot, "explicit-state");
        var envState = Path.Combine(_tempRoot, "env-state");
        var baseOverride = Path.Combine(_tempRoot, "default-base");

        var env = new Dictionary<string, string?>
        {
            [WorkspaceDefaultsResolver.StateDirEnvVar] = envState
        };
        string? ReadEnv(string key) => env.TryGetValue(key, out var v) ? v : null;

        Assert.Equal(
            Path.GetFullPath(explicitState),
            WorkspaceDefaultsResolver.ResolveStateDir(explicitState, null, repoDir, ReadEnv, baseOverride));

        Assert.Equal(
            Path.GetFullPath(envState),
            WorkspaceDefaultsResolver.ResolveStateDir(null, null, repoDir, ReadEnv, baseOverride));

        var defaultResolved = WorkspaceDefaultsResolver.ResolveStateDir(null, null, repoDir, _ => null, baseOverride);
        Assert.Equal(
            WorkspaceDefaultsResolver.ComputeDefaultStateDir(repoDir, baseOverride),
            defaultResolved);
    }

    [Fact]
    public async Task Cli_EndToEndFlow_WorksWithoutExplicitWorkspaceOrStateDirFlags()
    {
        var repoDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "cli-portable-repo")).FullName;
        var stateRoot = Path.Combine(_tempRoot, "portable-state");
        CreateMinimalDotNetTestProject(repoDir);

        var bootstrapper = new GitRepositoryBootstrapper();
        await bootstrapper.InitializeRepositoryAsync(repoDir);
        Assert.True(await bootstrapper.StageAndCommitBootstrapFilesAsync(
            repoDir,
            ["SamplePortable.Tests.csproj", "SmokeTests.cs"],
            "chore: seed test repo"));

        var nestedDir = Directory.CreateDirectory(Path.Combine(repoDir, "nested")).FullName;
        var env = new Dictionary<string, string?>
        {
            [WorkspaceDefaultsResolver.StateDirEnvVar] = stateRoot
        };

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            getCurrentDirectory: () => nestedDir);

        var (initCode, initOut, initErr) = await InvokeAsync(
            app,
            "init",
            "--id", "WI-PORT-01",
            "--title", "Portable CLI defaults",
            "--spec", "docs/spec.md",
            "--adr", "docs/adr.md",
            "--target", "dotnet:.");
        Assert.Equal(CliExitCodes.Success, initCode);
        Assert.Equal(string.Empty, initErr);
        Assert.Contains("AwaitingSpecApproval", initOut);

        var (approveCode, _, approveErr) = await InvokeAsync(app, "approve-spec", "--id", "WI-PORT-01");
        Assert.Equal(CliExitCodes.Success, approveCode);
        Assert.Equal(string.Empty, approveErr);

        var (runCode, runOut, runErr) = await InvokeAsync(app, "run", "--id", "WI-PORT-01", "--stub");
        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("AwaitingAcceptance", runOut);

        var (statusCode, statusOut, _) = await InvokeAsync(app, "status", "--id", "WI-PORT-01", "--json");
        Assert.Equal(CliExitCodes.Success, statusCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(statusOut))
        {
            Assert.Equal("WI-PORT-01", doc.RootElement.GetProperty("workItemId").GetString());
            Assert.Equal("AwaitingAcceptance", doc.RootElement.GetProperty("state").GetString());
        }

        var (diffCode, diffOut, _) = await InvokeAsync(app, "diff", "--id", "WI-PORT-01", "--stat", "--json");
        Assert.Equal(CliExitCodes.Success, diffCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(diffOut))
        {
            Assert.Equal("WI-PORT-01", doc.RootElement.GetProperty("workItemId").GetString());
            Assert.True(doc.RootElement.GetProperty("statOnly").GetBoolean());
        }

        var (acceptCode, acceptOut, acceptErr) = await InvokeAsync(app, "accept", "--id", "WI-PORT-01");
        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);
        Assert.Contains("Accepted", acceptOut);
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

    private static void CreateMinimalDotNetTestProject(string projectDir)
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
              <ItemGroup>
                <Using Include="Xunit" />
              </ItemGroup>
            </Project>
            """;

        const string testCode = """
            namespace PortableTarget.Tests;

            public sealed class SmokeTests
            {
                [Fact]
                public void Passes() => Assert.True(true);
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "SamplePortable.Tests.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "SmokeTests.cs"), testCode);
    }
}
