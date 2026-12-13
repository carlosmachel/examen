using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Domain;
using Factory.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Factory.Tests;

// ADR-013 Verification Criteria, section 2: HITL checkpoints over real JSON-RPC with a simulated host form.
public sealed class FactoryMcpHitlElicitationTests : IDisposable
{
    private const string ApproveSpec = "factory_approve_spec";
    private const string Accept = "factory_accept";
    private const string Reject = "factory_reject";
    private const string RequestChanges = "factory_request_changes";
    private const string Resume = "factory_resume";
    private const string SmokeTest = "factory_smoke_test";

    private const string WorkItemId = "WI-HITL";
    private const string FormActor = "Ana Human";
    private const string ArgumentActor = "model-chosen-actor";
    private const string Feedback = "Please cover the empty-input case";
    private const string Guidance = "Split the change into smaller steps";
    private const string RejectReason = "Out of scope for this release";

    private static readonly string[] AllTools = [ApproveSpec, Accept, Reject, RequestChanges, Resume, SmokeTest];
    private static readonly string[] Eras = [McpProtocolEras.Legacy, McpProtocolEras.Mrtr];

    private readonly string _tempRoot;
    private readonly string _stateDir;
    private readonly string _repoRoot;
    private readonly string _worktreeDir;
    private readonly HitlWorkItemSeeder _seeder;

    public FactoryMcpHitlElicitationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sf-mcp-hitl-{Guid.NewGuid():N}");
        _stateDir = Path.Combine(_tempRoot, "state");
        _repoRoot = Path.Combine(_tempRoot, "repo");
        _worktreeDir = Path.Combine(_tempRoot, "worktree");
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(_repoRoot);
        Directory.CreateDirectory(Path.Combine(_worktreeDir, "sub"));
        _seeder = new HitlWorkItemSeeder(_stateDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    public static TheoryData<string> Tools() => new(AllTools);

    public static TheoryData<string> FsmTools() => new(AllTools.Where(static tool => tool != SmokeTest));

    public static TheoryData<string, string> ToolsByEra()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in AllTools)
        {
            foreach (var era in Eras)
            {
                data.Add(tool, era);
            }
        }

        return data;
    }

    public static TheoryData<string, string, string> ToolsByEraByRefusal()
    {
        string[] refusals = ["decline", "cancel", "deny", "empty-actor", "whitespace-actor"];
        var data = new TheoryData<string, string, string>();
        foreach (var tool in AllTools)
        {
            foreach (var era in Eras)
            {
                foreach (var refusal in refusals)
                {
                    data.Add(tool, era, refusal);
                }
            }
        }

        return data;
    }

    public static TheoryData<string, ElicitationSupport, string> ToolsByUnsupportedClientByEra()
    {
        var data = new TheoryData<string, ElicitationSupport, string>();
        foreach (var tool in AllTools)
        {
            foreach (var support in new[] { ElicitationSupport.None, ElicitationSupport.UrlOnly })
            {
                foreach (var era in Eras)
                {
                    data.Add(tool, support, era);
                }
            }
        }

        return data;
    }

    public static TheoryData<string, string, bool> ToolsByEraByConcurrentChange()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var tool in AllTools)
        {
            foreach (var era in Eras)
            {
                data.Add(tool, era, true);
                // The smoke test is not an FSM transition: ADR-013 only requires its state to still allow it.
                if (tool != SmokeTest)
                {
                    data.Add(tool, era, false);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ToolsByEra))]
    public async Task ApprovedForm_AppliesTheAction_AuditsTheFormActor_AndIgnoresToolArguments(string tool, string era)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, HitlAnswers.Approve(FormActor)));

        // The model claims a different actor and even 'false': in elicitation mode neither argument matters.
        var result = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: ArgumentActor, confirmed: false));

        Assert.False(result.IsError ?? false, ErrorText(result));
        Assert.Single(session.Elicitations);
        AssertProtocolEra(session, era);

        var after = await _seeder.LoadAsync(WorkItemId);
        Assert.DoesNotContain(after.TransitionHistory, transition => transition.Actor.Contains(ArgumentActor, StringComparison.Ordinal));
        using var payload = JsonDocument.Parse(ResultText(result));
        Assert.Equal(McpHumanConfirmationMethods.Elicitation, payload.RootElement.GetProperty("hitlConfirmation").GetString());

        if (tool == SmokeTest)
        {
            Assert.Equal($"mcp:{FormActor}", payload.RootElement.GetProperty("confirmedBy").GetString());
            Assert.True(payload.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.True(_seeder.AnySmokeLogWritten());
            Assert.Equal(before.Item.TransitionHistory, after.TransitionHistory);
            return;
        }

        Assert.Equal(ExpectedStateAfterApproval(tool), after.State);
        Assert.Equal(before.Item.TransitionHistory.Count + 1, after.TransitionHistory.Count);
        var applied = after.TransitionHistory[^1];
        Assert.Equal($"mcp:{FormActor}", applied.Actor);
        Assert.Contains("HITL via elicitation", applied.Reason, StringComparison.Ordinal);
        Assert.Equal($"mcp:{FormActor}", payload.RootElement.GetProperty("actor").GetString());
    }

    [Theory]
    [MemberData(nameof(ToolsByEraByRefusal))]
    public async Task RefusedForm_FailsWithoutChangingTheFsm(string tool, string era, string refusal)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, RefusalAnswer(refusal)));

        var result = await session.Client.CallToolAsync(tool, ToolArguments(tool));

        Assert.True(result.IsError, $"'{tool}' must fail on '{refusal}'.");
        Assert.Contains("Nothing was changed", ErrorText(result), StringComparison.Ordinal);
        Assert.Single(session.Elicitations);
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [MemberData(nameof(ToolsByEra))]
    public async Task RequestCancelledWhileElicitationIsPending_FailsWithoutChangingTheFsm(string tool, string era)
    {
        var before = await SeedForApprovalAsync(tool);
        using var callCancellation = new CancellationTokenSource();
        var answerWithdrawn = new TaskCompletionSource();
        await using var session = await HitlRpcSession.StartAsync(new HitlClientProfile(
            era,
            ElicitationSupport.Form,
            async (_, handlerToken) =>
            {
                // The human has not answered yet when the client cancels the tools/call request.
                await callCancellation.CancelAsync();
                await using (handlerToken.Register(() => answerWithdrawn.TrySetResult()))
                {
                    await answerWithdrawn.Task;
                }

                return new ElicitResult { Action = "cancel" };
            }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.Client.CallToolAsync(tool, ToolArguments(tool), cancellationToken: callCancellation.Token).AsTask());

        // Legacy: the server tool handler runs to completion once the cancellation reaches it. MRTR: the handler
        // stays suspended until a retry that never comes, so it cannot reach the FSM either.
        if (era == McpProtocolEras.Legacy)
        {
            await session.WaitForServerToolCallToFinishAsync();
            var outcome = Assert.Single(session.ServerToolOutcomes);
            Assert.Contains("confirmation request was cancelled", outcome, StringComparison.Ordinal);
        }

        Assert.Single(session.Elicitations);
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [MemberData(nameof(ToolsByEra))]
    public async Task ElicitationTransportError_FailsWithoutChangingTheFsm(string tool, string era)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(new HitlClientProfile(
            era,
            ElicitationSupport.Form,
            static (_, _) => throw new IOException("Simulated host failure while showing the form.")));

        var failure = await Record.ExceptionAsync(async () =>
        {
            var result = await session.Client.CallToolAsync(tool, ToolArguments(tool));
            Assert.True(result.IsError, $"'{tool}' must fail when the elicitation fails.");
        });

        // Legacy returns a tool error; MRTR surfaces the client-side failure to the caller. Both are refusals.
        Assert.True(failure is null or IOException or ModelContextProtocol.McpException, failure?.ToString());
        Assert.Single(session.Elicitations);
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [MemberData(nameof(ToolsByEra))]
    public async Task ConfirmationForm_HasExactlyTheRequiredDecisionAndActorFields(string tool, string era)
    {
        await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, HitlAnswers.Decline()));

        await session.Client.CallToolAsync(tool, ToolArguments(tool));

        var form = Assert.Single(session.Elicitations);
        Assert.Equal("form", form.Mode);
        var schema = JsonSerializer.SerializeToElement(form.RequestedSchema);
        var properties = schema.GetProperty("properties");
        Assert.Equal(["actor", "decision"], properties.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["actor", "decision"], schema.GetProperty("required").EnumerateArray().Select(static r => r.GetString()).Order(StringComparer.Ordinal));

        var decision = properties.GetProperty("decision");
        Assert.Equal("string", decision.GetProperty("type").GetString());
        Assert.Equal(["approve", "deny"], decision.GetProperty("enum").EnumerateArray().Select(static v => v.GetString()));
        Assert.False(decision.TryGetProperty("default", out _));

        var actor = properties.GetProperty("actor");
        Assert.Equal("string", actor.GetProperty("type").GetString());
        Assert.Equal(1, actor.GetProperty("minLength").GetInt32());
        Assert.False(actor.TryGetProperty("default", out _));
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task ConfirmationForm_MessageStatesWorkItemTransitionAndSideEffect(string tool)
    {
        await SeedForMessageAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form, HitlAnswers.Decline()));

        await session.Client.CallToolAsync(tool, ToolArguments(tool, merge: true));

        var message = Assert.Single(session.Elicitations).Message;
        foreach (var fragment in ExpectedMessageFragments(tool))
        {
            Assert.Contains(fragment, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ConfirmationForm_SmokeTestMessage_ShowsCustomWorkingDirectoryArgumentsAndTimeout()
    {
        await _seeder.SeedAwaitingAcceptanceAsync(WorkItemId, ActiveIsolation());
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form, HitlAnswers.Decline()));

        var args = ToolArguments(SmokeTest);
        args["options"] = new { arguments = new[] { "run", "--project", "App" }, relativeWorkingDirectory = "sub", timeoutSeconds = 45 };
        await session.Client.CallToolAsync(SmokeTest, args);

        var message = Assert.Single(session.Elicitations).Message;
        Assert.Contains("Arguments: [\"run\",\"--project\",\"App\"]", message, StringComparison.Ordinal);
        Assert.Contains($"Working directory: {Path.Combine(Path.GetFullPath(_worktreeDir), "sub")}", message, StringComparison.Ordinal);
        Assert.Contains("Timeout: 45 seconds", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmationForm_ResumeToSpecApprovalMessage_ShowsTheOtherTarget()
    {
        await _seeder.SeedEscalatedAsync(WorkItemId);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form, HitlAnswers.Decline()));

        var args = ToolArguments(Resume);
        args["returnToSpecApproval"] = true;
        await session.Client.CallToolAsync(Resume, args);

        var message = Assert.Single(session.Elicitations).Message;
        Assert.Contains("Transition: EscalatedToHuman -> AwaitingSpecApproval", message, StringComparison.Ordinal);
        Assert.Contains("revokes the spec approval", message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ToolsByUnsupportedClientByEra))]
    public async Task ClientWithoutFormElicitation_IsRefused_WithoutReceivingAnyElicitation(
        string tool,
        ElicitationSupport support,
        string era)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, support, HitlAnswers.Approve(FormActor)));

        var result = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: "carlos", confirmed: true));

        Assert.True(result.IsError);
        Assert.Contains("Factory.Cli", ErrorText(result), StringComparison.Ordinal);
        Assert.Empty(session.Elicitations);
        Assert.False(session.SawLegacyElicitation, "No elicitation/create may reach a client that did not declare form mode.");
        Assert.False(session.SawMrtrInputRequest, "No MRTR input request may reach a client that did not declare form mode.");
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("elicitation")]
    [InlineData("ELICITATION")]
    public void HitlMode_UnsetOrElicitation_SelectsElicitationMode(string? rawValue)
    {
        Assert.Equal(FactoryMcpHitlMode.Elicitation, FactoryMcpHitlOptions.FromEnvironment(_ => rawValue).Mode);
    }

    [Fact]
    public async Task HitlMode_Unset_ElicitsOverJsonRpc()
    {
        var before = await SeedForApprovalAsync(ApproveSpec);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form, HitlAnswers.Decline(), HitlMode: null));

        // Even a well-formed ADR-012 confirmation is not enough when the mode is left unset.
        var result = await session.Client.CallToolAsync(ApproveSpec, ToolArguments(ApproveSpec, actor: "carlos", confirmed: true));

        Assert.True(result.IsError);
        Assert.Single(session.Elicitations);
        await AssertFsmUnchangedAsync(before);
    }

    [Fact]
    public async Task HitlMode_IsReadOnceAtStartup_AndLaterChangesHaveNoEffect()
    {
        var reads = 0;
        Func<string, string?> environment = name =>
        {
            if (name != FactoryMcpHitlOptions.EnvironmentVariable)
            {
                return null;
            }

            // First read (startup) is unset; anything read afterwards would switch to the weaker mode.
            return Interlocked.Increment(ref reads) == 1 ? null : FactoryMcpHitlOptions.ConfirmationFlagValue;
        };

        await SeedForApprovalAsync(ApproveSpec);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form, HitlAnswers.Decline()),
            environment);

        for (var call = 0; call < 3; call++)
        {
            var result = await session.Client.CallToolAsync(ApproveSpec, ToolArguments(ApproveSpec, actor: "carlos", confirmed: true));
            Assert.True(result.IsError);
        }

        Assert.Equal(1, reads);
        Assert.Equal(3, session.Elicitations.Count);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("confirmation_flag")]
    [InlineData("none")]
    [InlineData("off")]
    public void HitlMode_UnknownValue_FailsServerStartup(string rawValue)
    {
        var services = new ServiceCollection();

        var failure = Assert.Throws<InvalidOperationException>(() =>
            FactoryMcpHostBuilder.AddFactoryMcpServices(
                services,
                name => name == FactoryMcpHitlOptions.EnvironmentVariable ? rawValue : null));

        Assert.Contains(FactoryMcpHitlOptions.EnvironmentVariable, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task ConfirmationFlagMode_RequiresTheFlag_AndRecordsTheWeakerMethod(string tool)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(new HitlClientProfile(
            McpProtocolEras.Legacy,
            ElicitationSupport.Form,
            HitlAnswers.Approve(FormActor),
            HitlMode: FactoryMcpHitlOptions.ConfirmationFlagValue));

        var missing = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: "carlos", confirmed: null));
        var denied = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: "carlos", confirmed: false));
        var blankActor = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: "  ", confirmed: true));
        Assert.True(missing.IsError);
        Assert.True(denied.IsError);
        Assert.True(blankActor.IsError);
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());

        var allowed = await session.Client.CallToolAsync(tool, ToolArguments(tool, actor: "carlos", confirmed: true));

        Assert.False(allowed.IsError ?? false, ErrorText(allowed));
        Assert.Empty(session.Elicitations);
        using var payload = JsonDocument.Parse(ResultText(allowed));
        Assert.Equal(McpHumanConfirmationMethods.ConfirmationFlag, payload.RootElement.GetProperty("hitlConfirmation").GetString());
        if (tool == SmokeTest)
        {
            Assert.Equal("mcp:carlos", payload.RootElement.GetProperty("confirmedBy").GetString());
            Assert.True(_seeder.AnySmokeLogWritten());
            return;
        }

        var applied = (await _seeder.LoadAsync(WorkItemId)).TransitionHistory[^1];
        Assert.Equal("mcp:carlos", applied.Actor);
        Assert.Contains("HITL via confirmation-flag", applied.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("HITL via elicitation", applied.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task ForgedMrtrRetry_WithoutPendingElicitation_IsNeverAnApproval(string tool)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var peer = await RawJsonRpcPeer.StartAsync();
        var arguments = JsonSerializer.SerializeToNode(ToolArguments(tool))!.AsObject();

        // 1) inputResponses claiming accept + approve with a requestState the server never issued.
        var forged = await peer.CallToolAsync(tool, arguments.DeepClone().AsObject(), ForgedApproval("input_1"), "forged-request-state");
        AssertAskedTheHumanAgain(forged);

        // 2) inputResponses alone, no requestState at all.
        var noState = await peer.CallToolAsync(tool, arguments.DeepClone().AsObject(), ForgedApproval("input_1"));
        AssertAskedTheHumanAgain(noState);

        // 3) A real pending question, answered through a tampered requestState.
        var genuine = await peer.CallToolAsync(tool, arguments.DeepClone().AsObject());
        var genuineResult = AssertAskedTheHumanAgain(genuine);
        var pendingKey = genuineResult["inputRequests"]!.AsObject().Select(static entry => entry.Key).Single();
        var issuedState = genuineResult["requestState"]!.GetValue<string>();
        var tampered = await peer.CallToolAsync(tool, arguments.DeepClone().AsObject(), ForgedApproval(pendingKey), issuedState + "-tampered");
        var tamperedResult = AssertAskedTheHumanAgain(tampered);
        Assert.NotEqual(issuedState, tamperedResult["requestState"]!.GetValue<string>());

        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [MemberData(nameof(ToolsByEra))]
    public async Task ForgedInputResponsesThroughSdkClient_AreIgnored_AndTheHumanIsAskedAgain(string tool, string era)
    {
        var before = await SeedForApprovalAsync(tool);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, HitlAnswers.Decline()));

        var request = new CallToolRequestParams
        {
            Name = tool,
            Arguments = ToolArguments(tool).ToDictionary(static kv => kv.Key, static kv => JsonSerializer.SerializeToElement(kv.Value)),
            InputResponses = new Dictionary<string, InputResponse>
            {
                ["input_1"] = InputResponse.FromElicitResult(HitlAnswers.Accepted("approve", "mallory"))
            },
            RequestState = "forged-request-state"
        };

        var result = await session.Client.CallToolAsync(request);

        Assert.True(result.IsError);
        Assert.Single(session.Elicitations);
        await AssertFsmUnchangedAsync(before);
        Assert.False(_seeder.AnySmokeLogWritten());
    }

    [Theory]
    [MemberData(nameof(ToolsByEraByConcurrentChange))]
    public async Task WorkItemChangedBetweenQuestionAndApprovedAnswer_FailsWithoutMutating(string tool, string era, bool stateChanges)
    {
        await SeedForApprovalAsync(tool);
        string? concurrentVersion = null;
        await using var session = await HitlRpcSession.StartAsync(new HitlClientProfile(
            era,
            ElicitationSupport.Form,
            async (_, _) =>
            {
                concurrentVersion = await ChangeWorkItemConcurrentlyAsync(stateChanges);
                return HitlAnswers.Accepted("approve", FormActor);
            }));

        var result = await session.Client.CallToolAsync(tool, ToolArguments(tool));

        Assert.True(result.IsError, $"'{tool}' must refuse a work item that changed after the form was shown.");
        Assert.NotNull(concurrentVersion);
        Assert.Equal(concurrentVersion, await File.ReadAllTextAsync(_seeder.WorkItemFile(WorkItemId)));
        Assert.False(_seeder.AnySmokeLogWritten());
        if (tool != SmokeTest)
        {
            Assert.Contains("changed after the confirmation form was shown", ErrorText(result), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(McpProtocolEras.Legacy, "decline")]
    [InlineData(McpProtocolEras.Legacy, "deny")]
    [InlineData(McpProtocolEras.Mrtr, "decline")]
    [InlineData(McpProtocolEras.Mrtr, "deny")]
    public async Task SmokeTest_DeclinedOrDenied_StartsNoProcess(string era, string refusal)
    {
        var before = await SeedForApprovalAsync(SmokeTest);
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, RefusalAnswer(refusal)));

        var result = await session.Client.CallToolAsync(SmokeTest, ToolArguments(SmokeTest, actor: "carlos", confirmed: true));

        Assert.True(result.IsError);
        Assert.False(Directory.Exists(_seeder.LogsDirectory), "No process may start, so no log directory may be created.");
        await AssertFsmUnchangedAsync(before);
    }

    // Regression for the ADR-012 bypass: without a human, resume/request_changes would reset FailedAttemptCount and let an
    // autonomous client loop past MaxAttempts.
    [Theory]
    [InlineData(McpProtocolEras.Legacy)]
    [InlineData(McpProtocolEras.Mrtr)]
    public async Task BypassRegression_AlwaysDecliningClient_CannotLeaveEscalationNorResetAttempts(string era)
    {
        const string escalatedId = "WI-ESCALATED";
        const string acceptanceId = "WI-ACCEPTANCE";
        await _seeder.SeedEscalatedAsync(escalatedId);
        await _seeder.SeedAwaitingAcceptanceAsync(acceptanceId);
        var escalatedBefore = await CaptureAsync(escalatedId);
        var acceptanceBefore = await CaptureAsync(acceptanceId);
        Assert.Equal(1, escalatedBefore.Item.FailedAttemptCount);
        Assert.Equal(1, acceptanceBefore.Item.FailedAttemptCount);

        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(era, ElicitationSupport.Form, HitlAnswers.Decline()));

        var attempts = 0;
        for (var round = 0; round < 3; round++)
        {
            foreach (var (tool, id, returnToSpec) in new[]
            {
                (Resume, escalatedId, false),
                (Resume, escalatedId, true),
                (Reject, escalatedId, false),
                (RequestChanges, acceptanceId, false),
                (Accept, acceptanceId, false),
                (Reject, acceptanceId, false)
            })
            {
                var args = ToolArguments(tool, workItemId: id, actor: "carlos", confirmed: true);
                if (tool == Resume)
                {
                    args["returnToSpecApproval"] = returnToSpec;
                }

                var result = await session.Client.CallToolAsync(tool, args);
                Assert.True(result.IsError, $"'{tool}' on '{id}' must not succeed without a human.");
                attempts++;
            }
        }

        Assert.Equal(attempts, session.Elicitations.Count);
        await AssertFsmUnchangedAsync(escalatedBefore);
        await AssertFsmUnchangedAsync(acceptanceBefore);
        Assert.Equal(WorkItemState.EscalatedToHuman, (await _seeder.LoadAsync(escalatedId)).State);
    }

    // Regression: the 2025-11-25 spec defines a blank "elicitation": {} capability as form mode. It must keep
    // counting as form-capable even if the SDK stops normalizing {} into a non-null Form, so the capability is sent
    // as raw JSON instead of through ElicitationCapability.
    [Theory]
    [InlineData(McpProtocolEras.Legacy, true)]
    [InlineData(McpProtocolEras.Legacy, false)]
    [InlineData(McpProtocolEras.Mrtr, true)]
    [InlineData(McpProtocolEras.Mrtr, false)]
    public async Task BlankElicitationCapability_IsTreatedAsFormMode(string era, bool approve)
    {
        var before = await SeedForApprovalAsync(ApproveSpec);
        await using var peer = await RawJsonRpcPeer.StartAsync();
        var blankCapability = new JsonObject { ["elicitation"] = new JsonObject() };
        var arguments = JsonSerializer.SerializeToNode(ToolArguments(ApproveSpec))!.AsObject();
        var answer = approve
            ? new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["decision"] = "approve", ["actor"] = FormActor } }
            : new JsonObject { ["action"] = "decline" };

        JsonObject response;
        if (era == McpProtocolEras.Legacy)
        {
            await peer.InitializeLegacyAsync(blankCapability);
            response = await peer.CallToolLegacyAsync(ApproveSpec, arguments, answer);
        }
        else
        {
            var question = AssertAskedTheHumanAgain(
                await peer.CallToolAsync(ApproveSpec, arguments.DeepClone().AsObject(), clientCapabilities: blankCapability));
            var key = question["inputRequests"]!.AsObject().Select(static entry => entry.Key).Single();
            response = await peer.CallToolAsync(
                ApproveSpec,
                arguments.DeepClone().AsObject(),
                new JsonObject { [key] = answer },
                question["requestState"]!.GetValue<string>(),
                blankCapability.DeepClone().AsObject());
        }

        var result = Assert.IsType<JsonObject>(response["result"]);
        var isError = result["isError"]?.GetValue<bool>() ?? false;
        if (!approve)
        {
            Assert.True(isError, response.ToJsonString());
            Assert.Contains("Nothing was changed", response.ToJsonString(), StringComparison.Ordinal);
            await AssertFsmUnchangedAsync(before);
            return;
        }

        Assert.False(isError, response.ToJsonString());
        var applied = await _seeder.LoadAsync(WorkItemId);
        Assert.Equal(WorkItemState.Implementing, applied.State);
        Assert.Equal($"mcp:{FormActor}", applied.TransitionHistory[^1].Actor);
        Assert.Contains("HITL via elicitation", applied.TransitionHistory[^1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HitlTools_Schema_KeepsActorAndConfirmationOptional_AndScopesThemToConfirmationFlagMode()
    {
        await using var session = await HitlRpcSession.StartAsync(
            new HitlClientProfile(McpProtocolEras.Legacy, ElicitationSupport.Form));

        var tools = (await session.Client.ListToolsAsync()).ToDictionary(static t => t.Name, StringComparer.Ordinal);

        foreach (var name in AllTools)
        {
            var schema = tools[name].ProtocolTool.InputSchema;
            var required = schema.TryGetProperty("required", out var requiredElement)
                ? requiredElement.EnumerateArray().Select(static r => r.GetString()).ToArray()
                : [];
            var properties = schema.GetProperty("properties");

            Assert.DoesNotContain("actor", required);
            Assert.DoesNotContain("humanApprovalConfirmed", required);
            Assert.False(properties.TryGetProperty("server", out _), $"'{name}' must not expose the injected server.");
            Assert.Contains("confirmation-flag", properties.GetProperty("actor").GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains("confirmation-flag", properties.GetProperty("humanApprovalConfirmed").GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains("elicitation", tools[name].Description, StringComparison.Ordinal);
        }
    }

    private static class McpHumanConfirmationMethods
    {
        public const string Elicitation = "HITL via elicitation";
        public const string ConfirmationFlag = "HITL via confirmation-flag";
    }

    private sealed record FsmSnapshot(string Id, string Json, WorkItemContext Item);

    private async Task<FsmSnapshot> SeedForApprovalAsync(string tool)
    {
        _ = tool switch
        {
            ApproveSpec => await _seeder.SeedAwaitingSpecApprovalAsync(WorkItemId),
            Resume => await _seeder.SeedEscalatedAsync(WorkItemId),
            SmokeTest => await _seeder.SeedAwaitingAcceptanceAsync(WorkItemId, ActiveIsolation()),
            _ => await _seeder.SeedAwaitingAcceptanceAsync(WorkItemId)
        };
        return await CaptureAsync(WorkItemId);
    }

    // Message checks never approve, so accept/reject can show their worktree and branch side effects safely.
    private async Task SeedForMessageAsync(string tool)
    {
        _ = tool switch
        {
            ApproveSpec => await _seeder.SeedAwaitingSpecApprovalAsync(WorkItemId),
            Resume => await _seeder.SeedEscalatedAsync(WorkItemId),
            _ => await _seeder.SeedAwaitingAcceptanceAsync(WorkItemId, ActiveIsolation())
        };
    }

    private async Task<FsmSnapshot> CaptureAsync(string id) =>
        new(id, await File.ReadAllTextAsync(_seeder.WorkItemFile(id)), await _seeder.LoadAsync(id));

    // "Unchanged" means byte-identical persistence, plus the fields ADR-013 names explicitly.
    private async Task AssertFsmUnchangedAsync(FsmSnapshot before)
    {
        Assert.Equal(before.Json, await File.ReadAllTextAsync(_seeder.WorkItemFile(before.Id)));
        var after = await _seeder.LoadAsync(before.Id);
        Assert.Equal(before.Item.State, after.State);
        Assert.Equal(before.Item.FailedAttemptCount, after.FailedAttemptCount);
        Assert.Equal(before.Item.Evidence, after.Evidence);
        Assert.Equal(before.Item.TransitionHistory, after.TransitionHistory);
    }

    private async Task<string> ChangeWorkItemConcurrentlyAsync(bool stateChanges)
    {
        var snapshot = (await _seeder.LoadAsync(WorkItemId)).ToSnapshot();
        var target = stateChanges ? WorkItemState.Rejected : snapshot.State;
        var concurrent = new StateTransition(
            snapshot.State,
            target,
            "Concurrent decision through Factory.Cli",
            "cli:someone-else",
            DateTimeOffset.UnixEpoch.AddDays(1));
        await _seeder.Store.SaveAsync(WorkItemContext.FromSnapshot(snapshot with
        {
            State = target,
            TransitionHistory = [.. snapshot.TransitionHistory, concurrent]
        }));
        return await File.ReadAllTextAsync(_seeder.WorkItemFile(WorkItemId));
    }

    private WorkspaceIsolationInfo ActiveIsolation() =>
        new(_repoRoot, _worktreeDir, $"factory/{WorkItemId}", "0123456789abcdef", IsActive: true);

    private Dictionary<string, object?> ToolArguments(
        string tool,
        string workItemId = WorkItemId,
        string? actor = ArgumentActor,
        bool? confirmed = true,
        bool merge = false)
    {
        var args = new Dictionary<string, object?> { ["stateDir"] = _stateDir, ["workItemId"] = workItemId };
        switch (tool)
        {
            case RequestChanges:
                args["feedback"] = Feedback;
                break;
            case Resume:
                args["guidance"] = Guidance;
                break;
            case Reject:
                args["reason"] = RejectReason;
                break;
            case Accept:
                args["merge"] = merge;
                break;
            case SmokeTest:
                args["executable"] = "dotnet";
                args["options"] = new { arguments = new[] { "--version" } };
                break;
            default:
                break;
        }

        if (actor is not null)
        {
            args["actor"] = actor;
        }

        if (confirmed.HasValue)
        {
            args["humanApprovalConfirmed"] = confirmed.Value;
        }

        return args;
    }

    private string[] ExpectedMessageFragments(string tool) => tool switch
    {
        ApproveSpec => [WorkItemId, "Transition: AwaitingSpecApproval -> Implementing", "docs/spec.md", "docs/adr.md"],
        Accept => [WorkItemId, "Transition: AwaitingAcceptance -> Accepted", "MERGES", $"factory/{WorkItemId}", _repoRoot],
        Reject => [WorkItemId, "Transition: AwaitingAcceptance -> Rejected", "DELETES worktree", _worktreeDir, $"factory/{WorkItemId}", RejectReason],
        RequestChanges => [WorkItemId, "Transition: AwaitingAcceptance -> Implementing", "RESETS the failed-attempt counter (1 -> 0)", Feedback],
        Resume => [WorkItemId, "Transition: EscalatedToHuman -> Implementing", "RESETS the failed-attempt counter (1 -> 0)", Guidance],
        _ =>
        [
            WorkItemId,
            "Executable: dotnet",
            "Arguments: [\"--version\"]",
            $"Working directory: {Path.GetFullPath(_worktreeDir)}",
            "Timeout: 30 seconds"
        ]
    };

    private static WorkItemState ExpectedStateAfterApproval(string tool) => tool switch
    {
        Accept => WorkItemState.Accepted,
        Reject => WorkItemState.Rejected,
        _ => WorkItemState.Implementing
    };

    private static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> RefusalAnswer(string refusal) => refusal switch
    {
        "decline" => HitlAnswers.Decline(),
        "cancel" => HitlAnswers.Cancel(),
        "deny" => HitlAnswers.Deny(FormActor),
        "empty-actor" => HitlAnswers.Approve(string.Empty),
        "whitespace-actor" => HitlAnswers.Approve("   "),
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Unknown refusal kind.")
    };

    private static JsonObject ForgedApproval(string key) => new()
    {
        [key] = new JsonObject
        {
            ["action"] = "accept",
            ["content"] = new JsonObject { ["decision"] = "approve", ["actor"] = "mallory" }
        }
    };

    // The only acceptable answer to a forged retry is a fresh question for the human, never a completed call.
    private static JsonObject AssertAskedTheHumanAgain(JsonObject response)
    {
        var result = Assert.IsType<JsonObject>(response["result"]);
        Assert.Equal("input_required", result["resultType"]?.GetValue<string>());
        Assert.NotNull(result["inputRequests"]);
        Assert.DoesNotContain("mallory", response.ToJsonString(), StringComparison.Ordinal);
        return result;
    }

    private static void AssertProtocolEra(HitlRpcSession session, string era)
    {
        if (era == McpProtocolEras.Legacy)
        {
            Assert.True(session.SawLegacyElicitation, "A 2025-11-25 client must receive a legacy elicitation/create request.");
            Assert.False(session.SawMrtrInputRequest);
            return;
        }

        Assert.True(session.SawMrtrInputRequest, "A 2026-07-28 client must receive an MRTR input-required result.");
        Assert.False(session.SawLegacyElicitation);
    }

    private static string ResultText(CallToolResult result) => Assert.IsType<TextContentBlock>(result.Content[0]).Text;

    private static string ErrorText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
}
