using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Cli;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Core.Telemetry;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Orchestrator.Engine;
using Factory.Orchestrator.Simulation;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace Factory.Tests;

public sealed class ObservabilityAndFinOpsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public ObservabilityAndFinOpsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-otel-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _stateDir = Path.Combine(_tempRoot, "state");
        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_stateDir);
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
    public async Task WorkflowEngine_EmitsParentAndChildActivities_AndMetrics_ViaBclListeners()
    {
        var uniqueId = $"WI-OTEL-{Guid.NewGuid():N}"[..18];
        var codingModel = $"coding-model-{Guid.NewGuid():N}";
        var reviewModel = $"review-model-{Guid.NewGuid():N}";

        var capturedActivities = new ConcurrentBag<Activity>();
        var longMeasurements = new ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)>();
        var doubleMeasurements = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, FactoryTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => capturedActivities.Add(activity)
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, FactoryTelemetry.MeterName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            longMeasurements.Add((instrument.Name, measurement, CopyTags(tags)));
        });
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
        {
            doubleMeasurements.Add((instrument.Name, measurement, CopyTags(tags)));
        });
        meterListener.Start();

        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem(uniqueId);
        await store.SaveAsync(item);

        var codingUsage = new AgentTokenUsage(InputTokens: 10_000, OutputTokens: 2_000, TotalTokens: 12_000);
        var reviewUsage = new AgentTokenUsage(InputTokens: 5_000, OutputTokens: 1_000, TotalTokens: 6_000);

        var codingAgent = new FixedTelemetryCodingAgent(codingUsage, iterationsUsed: 3);
        var reviewAgent = new FixedTelemetryReviewAgent(reviewUsage, iterationsUsed: 2);
        var verifier = new SimulatedBuildVerifier([]);

        var metadata = new WorkflowTelemetryMetadata(
            Coding: new StageExecutionMetadata("openai", codingModel, new LlmPricingRate(2.00m, 8.00m)),
            Review: new StageExecutionMetadata("azure-openai", reviewModel, new LlmPricingRate(1.00m, 4.00m)));

        var engine = new WorkflowEngine(store, codingAgent, verifier, reviewAgent, metadata);
        var finalContext = await engine.RunAutonomousLoopAsync(uniqueId);

        Assert.Equal(WorkItemState.AwaitingAcceptance, finalContext.State);
        Assert.Equal(3, finalContext.ExecutionHistory.Count);
        Assert.Equal(
            [ExecutionStage.Implementing, ExecutionStage.Verifying, ExecutionStage.Reviewing],
            finalContext.ExecutionHistory.Select(static r => r.Stage).ToArray());

        // Verify FinOps totals on context:
        // Coding: (10_000 * 2 + 2_000 * 8) / 1_000_000 = 0.036
        // Review: (5_000 * 1 + 1_000 * 4) / 1_000_000 = 0.009
        // Total = 0.045 USD
        Assert.Equal(15_000, finalContext.TotalTokenUsage?.InputTokens);
        Assert.Equal(3_000, finalContext.TotalTokenUsage?.OutputTokens);
        Assert.Equal(18_000, finalContext.TotalTokenUsage?.TotalTokens);
        Assert.Equal(0.045m, finalContext.TotalEstimatedCostUsd);

        // Filter activities strictly to this test's unique work item ID so parallel tests cannot interfere.
        var matchingActivities = capturedActivities
            .Where(a => string.Equals(a.GetTagItem(FactoryTelemetry.WorkItemId)?.ToString(), uniqueId, StringComparison.Ordinal))
            .ToArray();

        var runSpan = Assert.Single(matchingActivities, a => a.OperationName == "factory.run");
        var implementingSpan = Assert.Single(matchingActivities, a => a.OperationName == "factory.implementing");
        var verifyingSpan = Assert.Single(matchingActivities, a => a.OperationName == "factory.verifying");
        var reviewingSpan = Assert.Single(matchingActivities, a => a.OperationName == "factory.reviewing");

        Assert.Equal("Implementing", runSpan.GetTagItem(FactoryTelemetry.InitialState)?.ToString());
        Assert.Equal("AwaitingAcceptance", runSpan.GetTagItem(FactoryTelemetry.FinalState)?.ToString());

        // Verify parent-child trace correlation.
        foreach (var child in new[] { implementingSpan, verifyingSpan, reviewingSpan })
        {
            Assert.Equal(runSpan.TraceId, child.TraceId);
            Assert.Equal(runSpan.SpanId, child.ParentSpanId);
        }

        // Verify GenAI & Factory semantic tags on child spans.
        Assert.Equal("openai", implementingSpan.GetTagItem(FactoryTelemetry.GenAiSystem));
        Assert.Equal(codingModel, implementingSpan.GetTagItem(FactoryTelemetry.GenAiRequestModel));
        Assert.Equal(10_000L, implementingSpan.GetTagItem(FactoryTelemetry.GenAiInputTokens));
        Assert.Equal(2_000L, implementingSpan.GetTagItem(FactoryTelemetry.GenAiOutputTokens));
        Assert.True(Assert.IsType<bool>(verifyingSpan.GetTagItem(FactoryTelemetry.VerificationPassed)));
        Assert.True(Assert.IsType<bool>(reviewingSpan.GetTagItem(FactoryTelemetry.ReviewApproved)));
        Assert.Equal(5_000L, reviewingSpan.GetTagItem(FactoryTelemetry.GenAiInputTokens));
        Assert.Equal(1_000L, reviewingSpan.GetTagItem(FactoryTelemetry.GenAiOutputTokens));

        // Verify metric measurements filtered by this test's unique model identifiers.
        var codingInputMetric = Assert.Single(
            longMeasurements,
            m => m.Instrument == "gen_ai.client.token.usage.input"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), codingModel));
        Assert.Equal(10_000L, codingInputMetric.Value);

        var reviewOutputMetric = Assert.Single(
            longMeasurements,
            m => m.Instrument == "gen_ai.client.token.usage.output"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), reviewModel));
        Assert.Equal(1_000L, reviewOutputMetric.Value);

        var codingStageExec = Assert.Single(
            longMeasurements,
            m => m.Instrument == "factory.stage.executions"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), codingModel));
        Assert.Equal(1L, codingStageExec.Value);

        var codingDurationMetric = Assert.Single(
            doubleMeasurements,
            m => m.Instrument == "factory.stage.duration_ms"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), codingModel));
        Assert.True(codingDurationMetric.Value >= 0.0);

        var codingCostMetric = Assert.Single(
            doubleMeasurements,
            m => m.Instrument == "factory.finops.estimated_cost_usd"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), codingModel));
        Assert.Equal(0.036, codingCostMetric.Value, precision: 6);

        var reviewCostMetric = Assert.Single(
            doubleMeasurements,
            m => m.Instrument == "factory.finops.estimated_cost_usd"
                && Equals(m.Tags.GetValueOrDefault(FactoryTelemetry.GenAiRequestModel), reviewModel));
        Assert.Equal(0.009, reviewCostMetric.Value, precision: 6);
    }

    [Fact]
    public async Task Telemetry_NeverLeaksApiKeyOrRawPrompts_InActivityTags()
    {
        const string secretApiKey = "sk-super-secret-sentinel-99999";
        const string rawPromptSentinel = "RAW_SPEC_PROMPT_SENTINEL_XYZ_DO_NOT_LEAK";
        const string responseSentinel = "RAW_LLM_RESPONSE_SENTINEL_ABC_DO_NOT_LEAK";

        var uniqueId = $"WI-HYG-{Guid.NewGuid():N}"[..16];
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "specs"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "adr"));
        await File.WriteAllTextAsync(
            Path.Combine(_workspaceRoot, "docs", "specs", "s.md"),
            $"# Spec\nContains {rawPromptSentinel} and {secretApiKey}");
        await File.WriteAllTextAsync(
            Path.Combine(_workspaceRoot, "docs", "adr", "a.md"),
            "# ADR\nDecision.");

        var capturedActivities = new ConcurrentBag<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, FactoryTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => capturedActivities.Add(activity)
        };
        ActivitySource.AddActivityListener(activityListener);

        var codingClient = new QueueChatClient(
        [
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"Completed with {responseSentinel}"))
            {
                Usage = new UsageDetails { InputTokenCount = 320, OutputTokenCount = 80, TotalTokenCount = 400 }
            })
        ]);

        var reviewClient = new QueueChatClient(
        [
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                $$"""{"summary":"Verified {{responseSentinel}}","findings":[]}"""))
            {
                Usage = new UsageDetails { InputTokenCount = 210, OutputTokenCount = 45, TotalTokenCount = 255 }
            })
        ]);

        var pathGuard = new SafePathGuard(_workspaceRoot);
        var codingAgent = new NativeLlmCodingAgent(codingClient, pathGuard);
        var reviewAgent = new NativeReviewAgent(reviewClient, pathGuard);
        var store = new JsonFileWorkItemStore(_stateDir);

        var item = WorkItemContext.Create(uniqueId, $"Title {rawPromptSentinel}");
        item.SubmitForSpecApproval("docs/specs/s.md", "docs/adr/a.md");
        item.ApproveSpec();
        await store.SaveAsync(item);

        // Verify provider options also redact API keys while telemetry only carries provider/model.
        var options = new LlmProviderOptions("openai", "gpt-4o", ApiKey: secretApiKey, Role: FactoryAgentRole.Coding);
        Assert.DoesNotContain(secretApiKey, options.ToString(), StringComparison.Ordinal);

        var engine = new WorkflowEngine(
            store,
            codingAgent,
            new SimulatedBuildVerifier([]),
            reviewAgent,
            new WorkflowTelemetryMetadata(
                Coding: new StageExecutionMetadata(options.Provider, options.Model),
                Review: new StageExecutionMetadata("openai", "gpt-4o-mini")));

        await engine.RunAutonomousLoopAsync(uniqueId);

        var runSpan = Assert.Single(
            capturedActivities,
            a => a.OperationName == "factory.run"
                && string.Equals(a.GetTagItem(FactoryTelemetry.WorkItemId)?.ToString(), uniqueId, StringComparison.Ordinal));

        var traceActivities = capturedActivities.Where(a => a.TraceId == runSpan.TraceId).ToArray();
        var turnActivities = traceActivities.Where(a => a.OperationName == "factory.llm.turn").ToArray();
        Assert.Equal(2, turnActivities.Length);

        foreach (var activity in traceActivities)
        {
            foreach (var tag in activity.TagObjects)
            {
                var serializedValue = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain(secretApiKey, tag.Key, StringComparison.Ordinal);
                Assert.DoesNotContain(secretApiKey, serializedValue, StringComparison.Ordinal);
                Assert.DoesNotContain(rawPromptSentinel, serializedValue, StringComparison.Ordinal);
                Assert.DoesNotContain(responseSentinel, serializedValue, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void LlmPricingResolver_SupportsPerRoleOverrides_ZeroRate_AndValidation()
    {
        // Unconfigured returns null.
        Assert.Null(LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, _ => null));

        // Generic pair applies across roles.
        var genericEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LlmPricingResolver.InputCostPer1MEnvVar] = "2.50",
            [LlmPricingResolver.OutputCostPer1MEnvVar] = "10.00"
        };
        var genericCoding = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, k => genericEnv.GetValueOrDefault(k));
        Assert.NotNull(genericCoding);
        Assert.Equal(2.50m, genericCoding.InputCostPer1MTokens);
        Assert.Equal(10.00m, genericCoding.OutputCostPer1MTokens);

        // Role-specific override takes precedence over generic.
        var overrideEnv = new Dictionary<string, string>(genericEnv, StringComparer.Ordinal)
        {
            ["FACTORY_CODING_LLM_INPUT_COST_PER_1M"] = "5.00",
            ["FACTORY_CODING_LLM_OUTPUT_COST_PER_1M"] = "15.00",
            ["FACTORY_REVIEW_LLM_INPUT_COST_PER_1M"] = "0",
            ["FACTORY_REVIEW_LLM_OUTPUT_COST_PER_1M"] = "0",
            ["FACTORY_GRILL_LLM_INPUT_COST_PER_1M"] = "0.50"
        };

        var codingRate = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, k => overrideEnv.GetValueOrDefault(k));
        Assert.Equal(new LlmPricingRate(5.00m, 15.00m), codingRate);

        // Explicit zero rate is valid (e.g., local Ollama models).
        var reviewRate = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Review, k => overrideEnv.GetValueOrDefault(k));
        Assert.Equal(new LlmPricingRate(0m, 0m), reviewRate);
        Assert.Equal(0m, reviewRate!.CalculateUsd(new AgentTokenUsage(12_345, 6_789, 19_134)));

        // Partial pair defaults unset side to 0m without inheriting the other side from generic.
        var grillRate = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Grill, k => overrideEnv.GetValueOrDefault(k));
        Assert.Equal(new LlmPricingRate(0.50m, 0m), grillRate);

        // Null usage returns null; non-null usage rounds AwayFromZero to 6 decimal places.
        Assert.Null(codingRate!.CalculateUsd(null));
        var precisionRate = new LlmPricingRate(3m, 15m);
        Assert.Equal(0.000018m, precisionRate.CalculateUsd(new AgentTokenUsage(1, 1, 2)));

        // Validation rejects negative and non-numeric values.
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlmPricingRate(-0.01m, 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlmPricingRate(1m, -0.01m));

        var negativeEnv = new Dictionary<string, string> { ["FACTORY_LLM_INPUT_COST_PER_1M"] = "-1.5" };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, k => negativeEnv.GetValueOrDefault(k)));

        var invalidEnv = new Dictionary<string, string> { ["FACTORY_CODING_LLM_OUTPUT_COST_PER_1M"] = "not-a-number" };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, k => invalidEnv.GetValueOrDefault(k)));
    }

    [Fact]
    public async Task WorkItemContext_ExecutionHistory_PersistsAcrossSnapshotRoundTrip_AndAggregatesFinOps()
    {
        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem("WI-FINOPS-ROUNDTRIP");

        var baseTime = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Grill,
            AttemptNumber: 1,
            StartedAtUtc: baseTime,
            DurationMs: 420,
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Provider: "openai",
            Model: "gpt-4o-mini",
            IterationsUsed: 2,
            TokenUsage: new AgentTokenUsage(800, 200, 1000),
            EstimatedCostUsd: 0.000240m,
            Summary: "Drafted Spec and ADR."));

        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Implementing,
            AttemptNumber: 1,
            StartedAtUtc: baseTime.AddSeconds(2),
            DurationMs: 1_850,
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Provider: "azure-openai",
            Model: "gpt-5",
            IterationsUsed: 4,
            TokenUsage: new AgentTokenUsage(4_000, 1_500, 5_500),
            EstimatedCostUsd: 0.025000m,
            Summary: "Implemented feature."));

        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Verifying,
            AttemptNumber: 1,
            StartedAtUtc: baseTime.AddSeconds(5),
            DurationMs: 930,
            Succeeded: true,
            Summary: "Build and tests succeeded."));

        await store.SaveAsync(item);

        var reloaded = await store.LoadAsync(item.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(3, reloaded.ExecutionHistory.Count);
        Assert.Equal(3_200, reloaded.TotalDurationMs);
        Assert.Equal(4_800, reloaded.TotalTokenUsage?.InputTokens);
        Assert.Equal(1_700, reloaded.TotalTokenUsage?.OutputTokens);
        Assert.Equal(6_500, reloaded.TotalTokenUsage?.TotalTokens);
        Assert.Equal(0.025240m, reloaded.TotalEstimatedCostUsd);
        Assert.Equal("azure-openai", reloaded.ExecutionHistory[1].Provider);
        Assert.Equal("gpt-5", reloaded.ExecutionHistory[1].Model);

        // Backward compatibility: load a legacy JSON snapshot that predates ExecutionHistory.
        const string legacyId = "WI-LEGACY-NO-TELEMETRY";
        var legacyJson = JsonSerializer.Serialize(new
        {
            id = legacyId,
            title = "Legacy Work Item",
            state = "Implementing",
            failedAttemptCount = 0,
            maxAttempts = 3,
            specPath = "docs/specs/legacy.md",
            adrPath = "docs/adr/legacy.md",
            isSpecApproved = true,
            lastFailureReason = (string?)null,
            evidence = (object?)null,
            transitionHistory = Array.Empty<object>()
        });
        await File.WriteAllTextAsync(Path.Combine(_stateDir, $"{legacyId}.json"), legacyJson);

        var legacyLoaded = await store.LoadAsync(legacyId);
        Assert.NotNull(legacyLoaded);
        Assert.Empty(legacyLoaded.ExecutionHistory);
        Assert.Null(legacyLoaded.TotalTokenUsage);
        Assert.Null(legacyLoaded.TotalEstimatedCostUsd);
        Assert.Equal(0, legacyLoaded.TotalDurationMs);
    }

    [Fact]
    public async Task AgentInvocationTrackingChatClient_FormatsLiveMeterWithTokensAndElapsedTime()
    {
        var elapsedValues = new Queue<TimeSpan>(
        [
            TimeSpan.FromSeconds(0.2),
            TimeSpan.FromSeconds(0.9),
            TimeSpan.FromSeconds(1.5),
            TimeSpan.FromSeconds(4.2),
            TimeSpan.FromSeconds(5.1)
        ]);

        var progressMessages = new List<string>();
        var progress = new SynchronousProgress(progressMessages);

        var capturedTurnActivities = new ConcurrentBag<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, FactoryTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "factory.llm.turn")
                {
                    capturedTurnActivities.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(activityListener);

        var inner = new QueueChatClient(
        [
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "turn 1"))
            {
                Usage = new UsageDetails { InputTokenCount = 600, OutputTokenCount = 250, TotalTokenCount = 850 }
            }),
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "turn 2"))
            {
                Usage = new UsageDetails { InputTokenCount = 15_000, OutputTokenCount = 2_550, TotalTokenCount = 17_550 }
            })
        ]);

        using var tracker = new AgentInvocationTrackingChatClient(
            inner,
            maxIterations: 4,
            progress: progress,
            progressVerb: "Thinking",
            scopeLabel: "attempt 1/3",
            elapsedProvider: () => elapsedValues.Count > 0 ? elapsedValues.Dequeue() : TimeSpan.FromSeconds(9.9));

        await tracker.GetResponseAsync([new ChatMessage(ChatRole.User, "step 1")]);
        await tracker.GetResponseAsync([new ChatMessage(ChatRole.User, "step 2")]);

        Assert.Contains("Thinking (attempt 1/3, turn 1/4 | 0.2s)...", progressMessages);
        Assert.Contains("Thinking (attempt 1/3, turn 1/4 | 850 tok | 0.9s)...", progressMessages);
        Assert.Contains("Thinking (attempt 1/3, turn 2/4 | 850 tok | 1.5s)...", progressMessages);
        Assert.Contains("Thinking (attempt 1/3, turn 2/4 | 18.4k tok | 4.2s)...", progressMessages);

        Assert.Equal("850", AgentInvocationTrackingChatClient.FormatTokens(850));
        Assert.Equal("18.4k", AgentInvocationTrackingChatClient.FormatTokens(18_400));

        var matchingTurn = Assert.Single(
            capturedTurnActivities,
            a => Equals(a.GetTagItem(FactoryTelemetry.GenAiInputTokens), 15_000L));
        Assert.Equal(2, matchingTurn.GetTagItem(FactoryTelemetry.Turn));
        Assert.Equal(2_550L, matchingTurn.GetTagItem(FactoryTelemetry.GenAiOutputTokens));
    }

    [Fact]
    public async Task CliStatusAndRun_RenderFinOpsSummary_InPlainTextAndAnsiWithoutMarkupCrash()
    {
        var item = CreateImplementingWorkItem("WI-[FINOPS]-01");
        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Grill,
            AttemptNumber: 1,
            StartedAtUtc: DateTimeOffset.UtcNow,
            DurationMs: 250,
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Provider: "[custom-provider]",
            Model: "model[v1]",
            IterationsUsed: 1,
            TokenUsage: new AgentTokenUsage(500, 100, 600),
            EstimatedCostUsd: 0.002300m,
            Summary: "Drafted [spec]."));
        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Implementing,
            AttemptNumber: 1,
            StartedAtUtc: DateTimeOffset.UtcNow,
            DurationMs: 1_250,
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Provider: "openai",
            Model: "gpt-4o[preview]",
            IterationsUsed: 2,
            TokenUsage: new AgentTokenUsage(1_500, 500, 2_000),
            EstimatedCostUsd: 0.010000m,
            Summary: "Done."));

        // Plain-text rendering for both RunSummary and Status.
        using var plainOut = new StringWriter(CultureInfo.InvariantCulture);
        using var plainErr = new StringWriter(CultureInfo.InvariantCulture);
        var plainRenderer = new CliConsoleRenderer(plainOut, plainErr, ansiConsole: null);

        await plainRenderer.WriteRunSummaryAsync(item, useStub: false);
        await plainRenderer.WriteStatusAsync(item);

        var plainText = plainOut.ToString();
        Assert.Contains("Telemetry: Duration=1.50s | Tokens=2000 in / 600 out / 2600 total | EstCost=$0.0123", plainText);
        Assert.Contains("Grill(1, [custom-provider]/model[v1]): 0.25s", plainText);
        Assert.Contains("Implementing(1, openai/gpt-4o[preview]): 1.25s", plainText);

        // ANSI Spectre.Console rendering must escape bracketed provider/model names without crashing.
        using var ansiWriter = new StringWriter(CultureInfo.InvariantCulture);
        var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.Standard,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(ansiWriter)
        });
        var ansiRenderer = new CliConsoleRenderer(ansiWriter, plainErr, ansiConsole);

        await ansiRenderer.WriteRunSummaryAsync(item, useStub: false);
        await ansiRenderer.WriteStatusAsync(item);

        var ansiText = ansiWriter.ToString();
        Assert.Contains("Telemetry", ansiText);
        Assert.Contains("$0.0123", ansiText);
        Assert.Contains("[custom-provider]/model[v1]", ansiText);
        Assert.Contains("gpt-4o[preview]", ansiText);

        // Verify FactoryTelemetryHost returns zero-overhead no-op when OTLP endpoint is unset and validates bad URIs.
        using (var noOp = FactoryTelemetryHost.StartIfConfigured(_ => null))
        {
            Assert.NotNull(noOp);
        }

        Assert.Throws<LlmConfigurationException>(() =>
            FactoryTelemetryHost.StartIfConfigured(key => key == FactoryTelemetryHost.OtlpEndpointEnvVar ? "not-a-uri" : null));

        // End-to-end CLI grill (stub) + status verifies Grill stage telemetry is persisted and displayed.
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null);
        using var cliOut = new StringWriter(CultureInfo.InvariantCulture);
        using var cliErr = new StringWriter(CultureInfo.InvariantCulture);
        using var cliIn = new StringReader("answer 1\n/done\n");

        var grillExit = await app.RunAsync(
            [
                "grill",
                "--workspace", _workspaceRoot,
                "--state-dir", _stateDir,
                "--id", "WI-CLI-GRILL-TEL",
                "--title", "Grill Telemetry E2E",
                "--idea", "Verify grill records telemetry." ,
                "--stub"
            ],
            cliOut,
            cliErr,
            cliIn);
        Assert.Equal(CliExitCodes.Success, grillExit);

        using var statusOut = new StringWriter(CultureInfo.InvariantCulture);
        using var statusErr = new StringWriter(CultureInfo.InvariantCulture);
        var statusExit = await app.RunAsync(
            ["status", "--state-dir", _stateDir, "--id", "WI-CLI-GRILL-TEL"],
            statusOut,
            statusErr);
        Assert.Equal(CliExitCodes.Success, statusExit);
        Assert.Contains("Telemetry: Duration=", statusOut.ToString());
        Assert.Contains("Grill(1, stub/stub):", statusOut.ToString());
    }

    private static WorkItemContext CreateImplementingWorkItem(string id)
    {
        var item = WorkItemContext.Create(id, $"Work item {id}");
        item.SubmitForSpecApproval("docs/specs/s.md", "docs/adr/a.md");
        item.ApproveSpec();
        return item;
    }

    private static Dictionary<string, object?> CopyTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        return copy;
    }

    private sealed class SynchronousProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value) => sink.Add(value);
    }

    private sealed class FixedTelemetryCodingAgent(AgentTokenUsage tokenUsage, int iterationsUsed) : ICodingAgent
    {
        public Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentExecutionResult(
                Succeeded: true,
                StopReason: AgentStopReason.Completed,
                Summary: "Implemented changes.",
                ModifiedFiles: ["src/Feature.cs"],
                IterationsUsed: iterationsUsed,
                TokenUsage: tokenUsage,
                ErrorMessage: null));
    }

    private sealed class FixedTelemetryReviewAgent(AgentTokenUsage tokenUsage, int iterationsUsed) : IReviewAgent
    {
        public Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReviewResult(
                Succeeded: true,
                Summary: "Review approved.",
                Findings: [],
                StopReason: AgentStopReason.Completed,
                ErrorMessage: null,
                TokenUsage: tokenUsage,
                IterationsUsed: iterationsUsed));
    }

    private sealed class QueueChatClient(
        IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> handlers) : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _handlers = new(handlers);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_handlers.Count == 0)
            {
                throw new InvalidOperationException("No scripted chat response remaining.");
            }

            return _handlers.Dequeue()(messages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
