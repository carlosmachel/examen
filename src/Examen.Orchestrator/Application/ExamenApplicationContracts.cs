using Examen.Core.Domain;

namespace Examen.Orchestrator.Application;

public sealed class InitWorkItemRequest
{
    public required string WorkspacePath { get; init; }
    public required string StateDir { get; init; }
    public required string WorkItemId { get; init; }
    public required string Title { get; init; }
    public required string SpecPath { get; init; }
    public string? AdrPath { get; init; }
    public IReadOnlyList<string>? RawTargets { get; init; }
    public int MaxAttempts { get; init; } = WorkItemContext.DefaultMaxAttempts;
    public string Actor { get; init; } = "human";
}

public sealed record InitWorkItemOutcome(
    WorkItemContext WorkItem,
    ControlDataPlanePaths Planes);

public sealed record WorkItemDiffOutcome(
    WorkItemContext WorkItem,
    string DiffOutput);

public sealed record AcceptWorkItemOutcome(
    WorkItemContext WorkItem,
    WorkspaceIsolationInfo? FinalizedIsolation,
    bool MergedIntoSource);

public sealed record RejectWorkItemOutcome(
    WorkItemContext WorkItem,
    string? RolledBackBranch);

public sealed record ReopenSpecWorkItemOutcome(
    WorkItemContext WorkItem,
    string? DiscardedBranch);

public sealed class RunWorkItemRequest
{
    public required string WorkspacePath { get; init; }
    public required string StateDir { get; init; }
    public required string WorkItemId { get; init; }
    public bool UseStub { get; init; }
    public bool SkipReview { get; init; }
    public bool NoWorktree { get; init; }
    public bool AllowProtectedPaths { get; init; }
    public IReadOnlyList<string>? ProtectPaths { get; init; }
    public int? MaxIterations { get; init; }
    public int? AgentTimeoutSeconds { get; init; }
    public int? VerifyTimeoutSeconds { get; init; }
}

public sealed class SmokeTestRequest
{
    public required string StateDir { get; init; }
    public required string WorkItemId { get; init; }
    public required string Executable { get; init; }
    public IReadOnlyList<string>? Arguments { get; init; }
    public string? RelativeWorkingDirectory { get; init; }
    public int? TimeoutSeconds { get; init; }
}

public sealed record SmokeTestOutcome(
    string WorkItemId,
    WorkItemState WorkItemState,
    string WorktreePath,
    string WorkingDirectory,
    string Command,
    bool Succeeded,
    int? ExitCode,
    bool TimedOut,
    double DurationMs,
    int TimeoutSeconds,
    string Output,
    bool OutputTruncated,
    string? LogFilePath,
    string Summary);

public sealed class SmokeTestPolicyViolationException : InvalidOperationException
{
    public SmokeTestPolicyViolationException(string message)
        : base(message)
    {
    }
}
