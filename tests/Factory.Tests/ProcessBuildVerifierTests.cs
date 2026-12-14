using System.Diagnostics;
using System.Globalization;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Verification;

namespace Factory.Tests;

public sealed class ProcessBuildVerifierTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _logDirectory;

    public ProcessBuildVerifierTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-verifier-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _logDirectory = Path.Combine(_tempRoot, "logs");

        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_logDirectory);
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
                // Best-effort cleanup of temp workspace.
            }
        }
    }

    [Fact]
    public async Task DotNetAdapter_BuildAndTest_Succeeds_AndRecordsConciseEvidenceWithLogReferences()
    {
        var projectDir = Path.Combine(_workspaceRoot, "passing-app");
        CreateMinimalDotNetTestProject(projectDir, shouldPassTest: true);

        var options = new ProcessVerificationOptions(
            workspaceRoot: _workspaceRoot,
            logDirectory: _logDirectory,
            defaultTimeout: TimeSpan.FromMinutes(2));

        var verifier = new ProcessBuildVerifier(options);
        var item = CreateVerifyingWorkItem(
            "WI-DOTNET-OK",
            [new VerificationTarget(DotNetVerificationAdapter.StackId, "passing-app", Label: "backend")]);

        var result = await verifier.VerifyAsync(item);

        Assert.True(result.Passed, result.FailureReason);
        Assert.True(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Duration > TimeSpan.Zero);
        Assert.NotNull(result.Steps);
        Assert.Equal(2, result.Steps.Count);

        Assert.Equal("build", result.Steps[0].StepName);
        Assert.StartsWith("dotnet build", result.Steps[0].CommandHeader);
        Assert.True(result.Steps[0].Succeeded);
        Assert.Equal(0, result.Steps[0].ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Steps[0].LogFilePath));
        Assert.True(File.Exists(result.Steps[0].LogFilePath));

        Assert.Equal("test", result.Steps[1].StepName);
        Assert.StartsWith("dotnet test", result.Steps[1].CommandHeader);
        Assert.True(result.Steps[1].Succeeded);
        Assert.Equal(0, result.Steps[1].ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Steps[1].LogFilePath));
        Assert.True(File.Exists(result.Steps[1].LogFilePath));

        Assert.NotNull(result.Evidence);
        Assert.True(result.Evidence.IsSufficientForAcceptance);
        Assert.Equal(["backend"], result.Evidence.VerifiedTargets);
    }

    [Fact]
    public async Task DotNetAdapter_BuildFailure_ReturnsControlledFailureByExitCode_AndSkipsTestStep()
    {
        var projectDir = Path.Combine(_workspaceRoot, "broken-build");
        CreateBrokenDotNetBuildProject(projectDir);

        var options = new ProcessVerificationOptions(
            workspaceRoot: _workspaceRoot,
            logDirectory: _logDirectory,
            defaultTimeout: TimeSpan.FromMinutes(2));

        var verifier = new ProcessBuildVerifier(options);
        var item = CreateVerifyingWorkItem(
            "WI-DOTNET-BUILD-FAIL",
            [new VerificationTarget(DotNetVerificationAdapter.StackId, "broken-build")]);

        var result = await verifier.VerifyAsync(item);

        Assert.False(result.Passed);
        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.NotNull(result.ExitCode);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Null(result.Evidence);
        Assert.NotNull(result.Steps);
        Assert.Single(result.Steps);
        Assert.Equal("build", result.Steps[0].StepName);
        Assert.False(result.Steps[0].Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Steps[0].LogFilePath));
        Assert.True(File.Exists(result.Steps[0].LogFilePath));
    }

    [Fact]
    public async Task StepRunner_NonZeroExitCode_ReturnsControlledFailureWithExactExitCode()
    {
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(_workspaceRoot, _logDirectory));
        var target = new VerificationTarget("custom", ".");
        var step = CreateShellStep("exit-fail", "echo 'something went wrong' >&2; exit 42", "echo something went wrong 1>&2 & exit /b 42");

        var result = await runner.RunStepAsync(new VerificationStepRequest("WI-EXIT-42", target, step));

        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Equal(42, result.ExitCode);
        Assert.Contains("FAILED", result.Summary);
        Assert.Contains("exit=42", result.Summary);
        Assert.False(string.IsNullOrWhiteSpace(result.LogFilePath));
        Assert.True(File.Exists(result.LogFilePath));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("../../etc")]
    [InlineData("/etc")]
    [InlineData("../workspace-evil")]
    [InlineData("nonexistent-subdir")]
    [InlineData("   ")]
    public async Task StepRunner_InvalidOrOutOfScopeWorkingDirectory_ReturnsControlledFailureWithoutThrowing(string badWorkingDirectory)
    {
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(_workspaceRoot, _logDirectory));
        var target = new VerificationTarget("dotnet", badWorkingDirectory);
        var step = new VerificationStep("build", "dotnet", ["--version"]);

        var result = await runner.RunStepAsync(new VerificationStepRequest("WI-BAD-DIR", target, step));

        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.Contains("WorkingDirectory", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StepRunner_Timeout_KillsEntireProcessTree_AndReturnsTimedOutResult()
    {
        var childPidFile = Path.Combine(_workspaceRoot, "timeout-child.pid");
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            _logDirectory,
            defaultTimeout: TimeSpan.FromMilliseconds(900)));

        var target = new VerificationTarget("custom", ".");
        var step = CreateSpawnChildAndSleepStep("slow-step", childPidFile, sleepSeconds: 30);

        var result = await runner.RunStepAsync(new VerificationStepRequest("WI-TIMEOUT", target, step));

        Assert.False(result.Succeeded);
        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.Contains("TIMED_OUT", result.Summary);

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(childPidFile), "Expected parent process to record child PID before timeout.");
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidFile), CultureInfo.InvariantCulture);
            var childTerminated = await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3));
            Assert.True(childTerminated, $"Expected child process {childPid} to be killed by entireProcessTree.");
        }
    }

    [Fact]
    public async Task StepRunner_Cancellation_KillsEntireProcessTree_AndThrowsOperationCanceledException()
    {
        var childPidFile = Path.Combine(_workspaceRoot, "cancel-child.pid");
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            _logDirectory,
            defaultTimeout: TimeSpan.FromSeconds(30)));

        var target = new VerificationTarget("custom", ".");
        var step = CreateSpawnChildAndSleepStep("cancel-step", childPidFile, sleepSeconds: 30);

        using var cts = new CancellationTokenSource();
        var runTask = runner.RunStepAsync(new VerificationStepRequest("WI-CANCEL", target, step), cts.Token);

        var markerAppeared = await WaitForFileWithContentAsync(childPidFile, TimeSpan.FromSeconds(5));
        Assert.True(markerAppeared, "Expected child process PID marker file to be written before cancelling.");

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        if (!OperatingSystem.IsWindows())
        {
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidFile), CultureInfo.InvariantCulture);
            var childTerminated = await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3));
            Assert.True(childTerminated, $"Expected child process {childPid} to be killed on cancellation.");
        }
    }

    [Fact]
    public void DotNetAdapter_BuildSteps_DisablesBuildServers_WithAndWithoutTargetPath()
    {
        var adapter = new DotNetVerificationAdapter(
            new ProcessVerificationStepRunner(new ProcessVerificationOptions(_workspaceRoot, _logDirectory)));

        var withoutTargetPath = adapter.BuildSteps(new VerificationTarget(DotNetVerificationAdapter.StackId, "."));
        var withTargetPath = adapter.BuildSteps(
            new VerificationTarget(DotNetVerificationAdapter.StackId, ".", TargetPath: "App.slnx"));

        var buildWithout = Assert.Single(withoutTargetPath, step => step.Name == "build");
        var buildWith = Assert.Single(withTargetPath, step => step.Name == "build");

        Assert.Equal(["build", "--nologo", "--disable-build-servers"], buildWithout.Arguments);
        Assert.Equal(["build", "App.slnx", "--nologo", "--disable-build-servers"], buildWith.Arguments);
    }

    [Fact]
    public async Task StepRunner_DetachedGrandchildHoldingPipe_ReturnsExitCodeAndCapturedOutputWithoutHanging()
    {
        var grandchildPidFile = Path.Combine(_workspaceRoot, "detached-grandchild.pid");
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            _logDirectory,
            defaultTimeout: TimeSpan.FromSeconds(60)));

        var target = new VerificationTarget("custom", ".");
        var step = CreateDetachedGrandchildStep("detached-grandchild", grandchildPidFile, sleepSeconds: 30);

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await runner.RunStepAsync(new VerificationStepRequest("WI-DETACHED", target, step));
            stopwatch.Stop();

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(10),
                $"Expected RunStepAsync not to wait for the detached grandchild, took {stopwatch.Elapsed}.");
            Assert.True(result.Succeeded, result.Summary);
            Assert.False(result.TimedOut);
            Assert.Equal(0, result.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(result.LogFilePath));

            var log = await File.ReadAllTextAsync(result.LogFilePath);
            Assert.Contains("CHILD_OUTPUT_BEFORE_DETACHED_GRANDCHILD", log);
        }
        finally
        {
            await KillRecordedProcessAsync(grandchildPidFile);
        }
    }

    [Fact]
    public async Task PersistedWorkItemContextJson_AndSummary_ContainNoRawLogs_OnlyConciseSummaryAndLogReference()
    {
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            _logDirectory,
            defaultTimeout: TimeSpan.FromSeconds(30),
            maxSummaryLength: 400));

        var noisyStep = CreateNoisyOutputStep("noisy-build", lineCount: 300);
        var target = new VerificationTarget(
            DotNetVerificationAdapter.StackId,
            ".",
            Label: "backend",
            Steps: [noisyStep]);

        var verifier = new ProcessBuildVerifier([new DotNetVerificationAdapter(runner)]);
        var item = CreateVerifyingWorkItem("WI-NO-RAW-LOG", [target]);

        var verification = await verifier.VerifyAsync(item);

        Assert.True(verification.Passed, verification.FailureReason);
        Assert.NotNull(verification.Evidence);
        Assert.NotNull(verification.Steps);
        Assert.Single(verification.Steps);

        var stepResult = verification.Steps[0];
        Assert.False(string.IsNullOrWhiteSpace(stepResult.LogFilePath));
        Assert.True(File.Exists(stepResult.LogFilePath));

        var rawLogOnDisk = await File.ReadAllTextAsync(stepResult.LogFilePath);
        Assert.Contains("RAW_LOG_PAYLOAD_LINE_0150", rawLogOnDisk);
        Assert.True(rawLogOnDisk.Length > 10_000, "Expected raw log file on disk to contain full verbose output.");

        // Summary and Evidence must NOT contain raw verbose payload.
        Assert.DoesNotContain("RAW_LOG_PAYLOAD_LINE_0150", stepResult.Summary);
        Assert.DoesNotContain("RAW_LOG_PAYLOAD_LINE_0150", verification.Evidence.ExecutionOutput);
        Assert.Contains(stepResult.LogFilePath, stepResult.Summary);

        // Persist WorkItemContext to JSON and assert JSON stays compact and free of raw logs.
        item.RecordVerificationSuccess(verification.Evidence, actor: "orchestrator");

        var stateDir = Path.Combine(_tempRoot, "state");
        var store = new JsonFileWorkItemStore(stateDir);
        await store.SaveAsync(item);

        var persistedJsonPath = Path.Combine(stateDir, $"{item.Id}.json");
        var persistedJson = await File.ReadAllTextAsync(persistedJsonPath);

        Assert.DoesNotContain("RAW_LOG_PAYLOAD_LINE_0150", persistedJson);
        Assert.Contains("WI-NO-RAW-LOG", persistedJson);
        Assert.True(persistedJson.Length < 8_000, $"Expected persisted WorkItemContext JSON to stay compact, got {persistedJson.Length} chars.");

        var reloaded = await store.LoadAsync(item.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(WorkItemState.AwaitingAcceptance, reloaded.State);
        Assert.True(reloaded.Evidence?.IsSufficientForAcceptance);
        Assert.Equal(stepResult.LogFilePath, reloaded.Evidence?.VerificationSteps?[0].LogFilePath);
    }

    [Fact]
    public async Task StepRunner_LogWriteFailure_DoesNotFailMainVerification()
    {
        // Point LogDirectory at an existing regular file so Directory.CreateDirectory / log write fails safely.
        var blockingFile = Path.Combine(_tempRoot, "not-a-directory");
        await File.WriteAllTextAsync(blockingFile, "block directory creation");

        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            logDirectory: blockingFile,
            defaultTimeout: TimeSpan.FromSeconds(15)));

        var target = new VerificationTarget("custom", ".");
        var step = CreateShellStep("echo-ok", "echo ok", "echo ok");

        var result = await runner.RunStepAsync(new VerificationStepRequest("WI-LOG-ERR", target, step));

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Null(result.LogFilePath);
        Assert.False(string.IsNullOrWhiteSpace(result.LogWriteError));
        Assert.Contains("log_error:", result.Summary);
    }

    [Fact]
    public void WorkItemContext_MultiTargetVerification_RequiresAllConfiguredTargetEvidencesForHitl2()
    {
        var item = CreateVerifyingWorkItem(
            "WI-MULTI-TARGET",
            [
                new VerificationTarget("dotnet", "backend", Label: "backend"),
                new VerificationTarget("node", "frontend", Label: "frontend")
            ]);

        var partialEvidence = new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Backend verified only",
            ExecutionOutput: "[build] SUCCEEDED",
            CollectedAtUtc: DateTimeOffset.UtcNow,
            VerificationSteps:
            [
                new VerificationStepResult("build", "cmd", true, 0, false, TimeSpan.FromMilliseconds(50), "ok")
            ],
            VerifiedTargets: ["backend"]);

        Assert.Throws<InvalidStateTransitionException>(() => item.RecordVerificationSuccess(partialEvidence));
        Assert.Equal(WorkItemState.Verifying, item.State);

        var completeEvidence = partialEvidence with { VerifiedTargets = ["backend", "frontend"] };
        item.RecordVerificationSuccess(completeEvidence);

        Assert.Equal(WorkItemState.AwaitingAcceptance, item.State);
    }

    private static WorkItemContext CreateVerifyingWorkItem(
        string id,
        IReadOnlyList<VerificationTarget> targets)
    {
        var item = WorkItemContext.Create(id, $"Test work item {id}", verificationTargets: targets);
        item.SubmitForSpecApproval("docs/specs/test.md", "docs/adr/002.md");
        item.ApproveSpec();
        item.BeginVerification();
        return item;
    }

    private static VerificationStep CreateShellStep(string name, string unixCommand, string windowsCommand)
    {
        return OperatingSystem.IsWindows()
            ? new VerificationStep(name, "cmd.exe", ["/c", windowsCommand])
            : new VerificationStep(name, "/bin/sh", ["-c", unixCommand]);
    }

    private static VerificationStep CreateSpawnChildAndSleepStep(string name, string childPidFile, int sleepSeconds)
    {
        if (OperatingSystem.IsWindows())
        {
            return new VerificationStep(
                name,
                "cmd.exe",
                ["/c", $"echo 0 > \"{childPidFile}\" & ping -n {sleepSeconds + 1} 127.0.0.1 > nul"]);
        }

        // Passes childPidFile explicitly as $1 through ArgumentList (no string interpolation into shell syntax).
        const string script = "sleep \"$2\" & CHILD_PID=$!; printf '%s' \"$CHILD_PID\" > \"$1\"; wait \"$CHILD_PID\"";
        return new VerificationStep(
            name,
            "/bin/sh",
            ["-c", script, "sh", childPidFile, sleepSeconds.ToString(CultureInfo.InvariantCulture)]);
    }

    // The grandchild inherits stdout/stderr and outlives the child, holding the pipe open like a reused MSBuild node.
    private static VerificationStep CreateDetachedGrandchildStep(string name, string grandchildPidFile, int sleepSeconds)
    {
        if (OperatingSystem.IsWindows())
        {
            return new VerificationStep(
                name,
                "cmd.exe",
                ["/c", $"echo CHILD_OUTPUT_BEFORE_DETACHED_GRANDCHILD & start \"\" /b ping -n {sleepSeconds + 1} 127.0.0.1 & exit /b 0"]);
        }

        const string script = "printf 'CHILD_OUTPUT_BEFORE_DETACHED_GRANDCHILD\\n'; sleep \"$2\" & printf '%s' \"$!\" > \"$1\"; exit 0";
        return new VerificationStep(
            name,
            "/bin/sh",
            ["-c", script, "sh", grandchildPidFile, sleepSeconds.ToString(CultureInfo.InvariantCulture)]);
    }

    private static async Task KillRecordedProcessAsync(string pidFile)
    {
        if (!File.Exists(pidFile))
        {
            return;
        }

        if (!int.TryParse(await File.ReadAllTextAsync(pidFile), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
        {
            return;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
    }

    private static VerificationStep CreateNoisyOutputStep(string name, int lineCount)
    {
        if (OperatingSystem.IsWindows())
        {
            return new VerificationStep(
                name,
                "cmd.exe",
                ["/c", $"for /L %i in (1,1,{lineCount}) do @echo RAW_LOG_PAYLOAD_LINE_0%i xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"]);
        }

        var script = $"i=1; while [ $i -le {lineCount} ]; do printf 'RAW_LOG_PAYLOAD_LINE_%04d xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\\n' $i; i=$((i+1)); done";
        return new VerificationStep(name, "/bin/sh", ["-c", script]);
    }

    private static async Task<bool> WaitForFileWithContentAsync(string filePath, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(filePath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(filePath);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return true;
                    }
                }
                catch (IOException)
                {
                    // File might still be being written.
                }
            }

            await Task.Delay(25);
        }

        return false;
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    private static void CreateMinimalDotNetTestProject(string projectDir, bool shouldPassTest)
    {
        Directory.CreateDirectory(projectDir);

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

        var testCode = $$"""
            namespace SampleTarget.Tests;

            public sealed class SmokeTests
            {
                [Fact]
                public void DeterministicCheck()
                {
                    Assert.True({{(shouldPassTest ? "true" : "false")}});
                }
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "SampleTarget.Tests.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "SmokeTests.cs"), testCode);
    }

    private static void CreateBrokenDotNetBuildProject(string projectDir)
    {
        Directory.CreateDirectory(projectDir);

        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """;

        const string brokenCode = """
            namespace BrokenTarget;

            public sealed class Broken
            {
                public int Value => UndefinedIdentifierThatWillNotCompile;
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "BrokenTarget.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "Broken.cs"), brokenCode);
    }
}
