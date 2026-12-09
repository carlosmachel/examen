using System.Diagnostics;
using System.Diagnostics.Metrics;
using Factory.Core.Domain;

namespace Factory.Core.Telemetry;

public static class FactoryTelemetry
{
    public const string SourceName = "SoftwareFactory";
    public const string MeterName = "SoftwareFactory";

    public const string WorkItemId = "factory.work_item.id";
    public const string Stage = "factory.stage";
    public const string Attempt = "factory.attempt";
    public const string Role = "factory.role";
    public const string Succeeded = "factory.succeeded";
    public const string StopReason = "factory.stop_reason";
    public const string Turn = "factory.turn";
    public const string IterationsUsed = "factory.iterations_used";
    public const string InitialState = "factory.initial_state";
    public const string FinalState = "factory.final_state";
    public const string GenAiSystem = "gen_ai.system";
    public const string GenAiRequestModel = "gen_ai.request.model";
    public const string GenAiInputTokens = "gen_ai.usage.input_tokens";
    public const string GenAiOutputTokens = "gen_ai.usage.output_tokens";
    public const string VerificationPassed = "factory.verification.passed";
    public const string ReviewApproved = "factory.review.approved";

    public static readonly ActivitySource ActivitySource = new(SourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    public static readonly Counter<long> StageExecutionsTotal = Meter.CreateCounter<long>(
        "factory.stage.executions",
        unit: "{execution}",
        description: "Total stage executions in SoftwareFactory.");

    public static readonly Counter<long> InputTokensTotal = Meter.CreateCounter<long>(
        "gen_ai.client.token.usage.input",
        unit: "{token}",
        description: "Total LLM input tokens consumed.");

    public static readonly Counter<long> OutputTokensTotal = Meter.CreateCounter<long>(
        "gen_ai.client.token.usage.output",
        unit: "{token}",
        description: "Total LLM output tokens consumed.");

    public static readonly Counter<double> EstimatedCostUsdTotal = Meter.CreateCounter<double>(
        "factory.finops.estimated_cost_usd",
        unit: "USD",
        description: "Estimated LLM spend in USD based on configured pricing rates.");

    public static readonly Histogram<double> StageDurationMs = Meter.CreateHistogram<double>(
        "factory.stage.duration_ms",
        unit: "ms",
        description: "Duration of SoftwareFactory stage executions in milliseconds.");

    public static void ApplyStageTags(Activity? activity, ExecutionTelemetryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (activity is null)
        {
            return;
        }

        activity.SetTag(Stage, FormatStageName(record.Stage));
        activity.SetTag(Attempt, record.AttemptNumber);
        activity.SetTag(Succeeded, record.Succeeded);

        if (record.StopReason.HasValue)
        {
            activity.SetTag(StopReason, record.StopReason.Value.ToString());
        }

        if (!string.IsNullOrWhiteSpace(record.Provider))
        {
            activity.SetTag(GenAiSystem, record.Provider.Trim());
        }

        if (!string.IsNullOrWhiteSpace(record.Model))
        {
            activity.SetTag(GenAiRequestModel, record.Model.Trim());
        }

        if (record.IterationsUsed.HasValue)
        {
            activity.SetTag(IterationsUsed, record.IterationsUsed.Value);
        }

        ApplyTokenTags(activity, record.TokenUsage);
    }

    public static void RecordStageMetrics(ExecutionTelemetryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var tags = BuildMetricTags(record);
        StageExecutionsTotal.Add(1, tags);
        StageDurationMs.Record(record.DurationMs, tags);

        if (record.TokenUsage?.InputTokens is > 0)
        {
            InputTokensTotal.Add(record.TokenUsage.InputTokens.Value, tags);
        }

        if (record.TokenUsage?.OutputTokens is > 0)
        {
            OutputTokensTotal.Add(record.TokenUsage.OutputTokens.Value, tags);
        }

        if (record.EstimatedCostUsd is > 0m)
        {
            EstimatedCostUsdTotal.Add((double)record.EstimatedCostUsd.Value, tags);
        }
    }

    private static void ApplyTokenTags(Activity activity, AgentTokenUsage? tokenUsage)
    {
        if (tokenUsage is null)
        {
            return;
        }

        if (tokenUsage.InputTokens.HasValue)
        {
            activity.SetTag(GenAiInputTokens, tokenUsage.InputTokens.Value);
        }

        if (tokenUsage.OutputTokens.HasValue)
        {
            activity.SetTag(GenAiOutputTokens, tokenUsage.OutputTokens.Value);
        }
    }

    private static TagList BuildMetricTags(ExecutionTelemetryRecord record)
    {
        var tags = new TagList
        {
            { Stage, FormatStageName(record.Stage) },
            { Succeeded, record.Succeeded }
        };

        if (!string.IsNullOrWhiteSpace(record.Provider))
        {
            tags.Add(GenAiSystem, record.Provider.Trim());
        }

        if (!string.IsNullOrWhiteSpace(record.Model))
        {
            tags.Add(GenAiRequestModel, record.Model.Trim());
        }

        return tags;
    }

    private static string FormatStageName(ExecutionStage stage) => stage switch
    {
        ExecutionStage.Grill => "grill",
        ExecutionStage.Implementing => "implementing",
        ExecutionStage.Verifying => "verifying",
        ExecutionStage.Reviewing => "reviewing",
        _ => stage.ToString().ToLowerInvariant()
    };
}
