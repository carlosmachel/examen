using Examen.Agents.Native;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;
using Examen.Orchestrator.Engine;
using Examen.Orchestrator.Simulation;
using Microsoft.Extensions.AI;

namespace Examen.Tests;

public sealed class NativeLlmCodingAgentTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;

    public NativeLlmCodingAgentTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-native-agent-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_workspaceRoot);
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
    public void NativeCodingAgentOptions_UsesFieldValidatedDefaults()
    {
        var options = new NativeCodingAgentOptions();

        Assert.Equal(25, options.MaxIterationsPerRequest);
        Assert.Equal(TimeSpan.FromMinutes(5), options.ExecutionTimeout);
    }

    [Fact]
    public async Task ExecuteAsync_RunsToolCallWorkflow_UpdatesFiles_AndReturnsStructuredResult()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src"));
        await File.WriteAllTextAsync(
            Path.Combine(_workspaceRoot, "src", "MathOps.cs"),
            "public static class MathOps\n{\n    public static int Add(int a, int b) => a - b;\n}\n");

        IReadOnlyList<string>? observedToolNames = null;
        string? observedInitialPrompt = null;

        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                observedToolNames = options?.Tools?.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                observedInitialPrompt = string.Join("\n", messages.Select(m => m.Text));

                var call = new FunctionCallContent(
                    "call-1",
                    "list_files",
                    new Dictionary<string, object?> { ["relativePath"] = "." });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
                {
                    Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 }
                });
            },
            (_, _, _) =>
            {
                var call = new FunctionCallContent(
                    "call-2",
                    "read_file",
                    new Dictionary<string, object?> { ["relativePath"] = "src/MathOps.cs" });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
                {
                    Usage = new UsageDetails { InputTokenCount = 140, OutputTokenCount = 25, TotalTokenCount = 165 }
                });
            },
            (_, _, _) =>
            {
                var editCall = new FunctionCallContent(
                    "call-3",
                    "edit_file",
                    new Dictionary<string, object?>
                    {
                        ["relativePath"] = "src/MathOps.cs",
                        ["oldText"] = "    public static int Add(int a, int b) => a - b;",
                        ["newText"] = "    public static int Add(int a, int b) => a + b;"
                    });

                var writeCall = new FunctionCallContent(
                    "call-4",
                    "write_file",
                    new Dictionary<string, object?>
                    {
                        ["relativePath"] = "src/Notes.txt",
                        ["content"] = "Fixed Add implementation."
                    });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [editCall, writeCall]))
                {
                    Usage = new UsageDetails { InputTokenCount = 180, OutputTokenCount = 45, TotalTokenCount = 225 }
                });
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fixed MathOps.Add and added src/Notes.txt."))
            {
                Usage = new UsageDetails { InputTokenCount = 210, OutputTokenCount = 15, TotalTokenCount = 225 }
            })
        ]);

        var agent = new NativeLlmCodingAgent(
            fakeClient,
            new SafePathGuard(_workspaceRoot),
            new NativeCodingAgentOptions(maxIterationsPerRequest: 6));

        var item = CreateImplementingWorkItem("WI-NATIVE-01");
        var request = new AgentExecutionRequest(
            Context: item,
            AttemptNumber: 2,
            PreviousFailureSummary: "[test] FAILED (exit=1) | diagnostic: Expected 5, Actual 1 in MathOps.Add");

        var result = await agent.ExecuteAsync(request);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Contains("Fixed MathOps.Add", result.Summary);
        Assert.Equal(["src/MathOps.cs", "src/Notes.txt"], result.ModifiedFiles);
        Assert.Equal(4, result.IterationsUsed);
        Assert.NotNull(result.TokenUsage);
        Assert.Equal(630, result.TokenUsage.InputTokens);
        Assert.Equal(105, result.TokenUsage.OutputTokens);
        Assert.Equal(735, result.TokenUsage.TotalTokens);

        // Verify strictly 5 ACI file tools exposed (no shell, no build, no test).
        Assert.Equal(["delete_file", "edit_file", "list_files", "read_file", "write_file"], observedToolNames);

        // Verify previous failure summary was propagated to the prompt.
        Assert.NotNull(observedInitialPrompt);
        Assert.Contains("Expected 5, Actual 1 in MathOps.Add", observedInitialPrompt);

        // Verify actual files on disk.
        var updatedCode = await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "src", "MathOps.cs"));
        Assert.Contains("a + b", updatedCode);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "src", "Notes.txt")));
    }

    [Fact]
    public async Task ExecuteAsync_StopsWithMaxIterationsReached_WhenModelLoopsOnToolCalls()
    {
        var callCounter = 0;
        var loopingClient = new ScriptedFakeChatClient(
            fallbackHandler: (_, _, _) =>
            {
                callCounter++;
                var call = new FunctionCallContent(
                    $"loop-{callCounter}",
                    "write_file",
                    new Dictionary<string, object?>
                    {
                        ["relativePath"] = $"src/iter-{callCounter}.txt",
                        ["content"] = $"iteration {callCounter}"
                    });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
                {
                    Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 10, TotalTokenCount = 60 }
                });
            });

        var agent = new NativeLlmCodingAgent(
            loopingClient,
            new SafePathGuard(_workspaceRoot),
            new NativeCodingAgentOptions(maxIterationsPerRequest: 2));

        var item = CreateImplementingWorkItem("WI-LOOP-01");
        var result = await agent.ExecuteAsync(new AgentExecutionRequest(item, AttemptNumber: 1));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentStopReason.MaxIterationsReached, result.StopReason);
        Assert.Equal(2, result.IterationsUsed);
        Assert.Equal(2, callCounter);
        Assert.Equal(["src/iter-1.txt", "src/iter-2.txt"], result.ModifiedFiles);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("MaximumIterationsPerRequest", result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTimedOut_WhenExecutionExceedsConfiguredTimeout()
    {
        var slowClient = new ScriptedFakeChatClient(
            fallbackHandler: async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Too late"));
            });

        var agent = new NativeLlmCodingAgent(
            slowClient,
            new SafePathGuard(_workspaceRoot),
            new NativeCodingAgentOptions(executionTimeout: TimeSpan.FromMilliseconds(150)));

        var item = CreateImplementingWorkItem("WI-TIMEOUT-01");
        var result = await agent.ExecuteAsync(new AgentExecutionRequest(item, AttemptNumber: 1));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentStopReason.TimedOut, result.StopReason);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsCancelled_WhenCallerTokenCancels()
    {
        using var cts = new CancellationTokenSource();

        var slowClient = new ScriptedFakeChatClient(
            fallbackHandler: async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Should not complete"));
            });

        var agent = new NativeLlmCodingAgent(
            slowClient,
            new SafePathGuard(_workspaceRoot),
            new NativeCodingAgentOptions(executionTimeout: TimeSpan.FromSeconds(30)));

        var item = CreateImplementingWorkItem("WI-CANCEL-01");
        var task = agent.ExecuteAsync(new AgentExecutionRequest(item, AttemptNumber: 1), cts.Token);

        await Task.Delay(80);
        await cts.CancelAsync();

        var result = await task;

        Assert.False(result.Succeeded);
        Assert.Equal(AgentStopReason.Cancelled, result.StopReason);
    }

    [Fact]
    public async Task WorkflowEngine_IntegratesWithNativeLlmCodingAgent_AndPropagatesVerifierFailureSummary()
    {
        var stateDir = Path.Combine(_tempRoot, "state");
        var store = new JsonFileWorkItemStore(stateDir);
        var item = CreateImplementingWorkItem("WI-ENGINE-NATIVE");
        await store.SaveAsync(item);

        var seenPrompts = new List<string>();
        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, _, _) =>
            {
                seenPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
                var call = new FunctionCallContent(
                    "attempt1-write",
                    "write_file",
                    new Dictionary<string, object?> { ["relativePath"] = "app.txt", ["content"] = "v1" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Wrote v1."))),
            (messages, _, _) =>
            {
                seenPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
                var call = new FunctionCallContent(
                    "attempt2-edit",
                    "edit_file",
                    new Dictionary<string, object?>
                    {
                        ["relativePath"] = "app.txt",
                        ["oldText"] = "v1",
                        ["newText"] = "v2"
                    });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Updated to v2.")))
        ]);

        var agent = new NativeLlmCodingAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var verifier = new SimulatedBuildVerifier(
        [
            VerificationResult.Failure("[test] FAILED (exit=1) | diagnostic: Expected v2 in app.txt")
        ]);

        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);
        var finalContext = await engine.RunAutonomousLoopAsync(item.Id);

        Assert.Equal(WorkItemState.AwaitingAcceptance, finalContext.State);
        Assert.Equal(1, finalContext.FailedAttemptCount);
        Assert.Equal(2, seenPrompts.Count);
        Assert.Contains("Expected v2 in app.txt", seenPrompts[1]);
        Assert.Equal("v2", await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "app.txt")));
    }

    [Fact]
    public async Task ExecuteAsync_InjectsSpecAndAdrContentIntoPrompt_AndReportsLiveProgressEvents()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "specs"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "adr"));
        await File.WriteAllTextAsync(
            Path.Combine(_workspaceRoot, "docs", "specs", "sample.md"),
            "# Spec: Real Feature\nMust parse XML .slnx files and emit Mermaid flowchart.");
        await File.WriteAllTextAsync(
            Path.Combine(_workspaceRoot, "docs", "adr", "003-native-coding-agent-and-aci.md"),
            "# ADR: XML Parser\nUse System.Xml.Linq.XDocument without external dependencies.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "Obsolete.txt"), "remove me");

        string? capturedPrompt = null;
        string? capturedInstructions = null;
        var reportedStatuses = new List<string>();
        var progress = new SyncProgress(reportedStatuses.Add);

        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                capturedInstructions = options?.Instructions;
                capturedPrompt = string.Join("\n", messages.Select(m => m.Text));
                var deleteCall = new FunctionCallContent(
                    "del-1",
                    "delete_file",
                    new Dictionary<string, object?> { ["relativePath"] = "Obsolete.txt" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [deleteCall])));
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Cleaned up Obsolete.txt.")))
        ]);

        var agent = new NativeLlmCodingAgent(
            fakeClient,
            new SafePathGuard(_workspaceRoot),
            new NativeCodingAgentOptions(),
            progress);

        var item = CreateImplementingWorkItem("WI-GROUNDED-01");
        var result = await agent.ExecuteAsync(new AgentExecutionRequest(item, AttemptNumber: 1));

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("=== SPEC (docs/specs/sample.md) ===", capturedPrompt);
        Assert.Contains("Must parse XML .slnx files", capturedPrompt);
        Assert.Contains("=== ADR (docs/adr/003-native-coding-agent-and-aci.md) ===", capturedPrompt);
        Assert.Contains("Use System.Xml.Linq.XDocument", capturedPrompt);
        Assert.NotNull(capturedInstructions);
        Assert.Contains("delete_file", capturedInstructions);
        Assert.Contains("NEVER leave stubs", capturedInstructions);
        Assert.Contains("TargetFramework", capturedInstructions);

        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "Obsolete.txt")));
        Assert.Equal(["Obsolete.txt"], result.ModifiedFiles);

        Assert.Contains(reportedStatuses, s => s.Contains("Thinking", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(reportedStatuses, s => s.Contains("Deleting Obsolete.txt", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SyncProgress(Action<string> onReport) : IProgress<string>
    {
        public void Report(string value) => onReport(value);
    }

    private static WorkItemContext CreateImplementingWorkItem(string id)
    {
        var item = WorkItemContext.Create(id, $"Native agent test {id}");
        item.SubmitForSpecApproval("docs/specs/sample.md", "docs/adr/003-native-coding-agent-and-aci.md");
        item.ApproveSpec();
        return item;
    }

    private sealed class ScriptedFakeChatClient : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _handlers;
        private readonly Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>? _fallbackHandler;

        public ScriptedFakeChatClient(
            IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>? scriptedHandlers = null,
            Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>? fallbackHandler = null)
        {
            _handlers = scriptedHandlers is null
                ? new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>()
                : new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>(scriptedHandlers);
            _fallbackHandler = fallbackHandler;
        }

        public ChatClientMetadata Metadata { get; } = new("ScriptedFakeChatClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_handlers.Count > 0)
            {
                return _handlers.Dequeue()(messages, options, cancellationToken);
            }

            if (_fallbackHandler is not null)
            {
                return _fallbackHandler(messages, options, cancellationToken);
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Streaming is not used in NativeLlmCodingAgent.");

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
