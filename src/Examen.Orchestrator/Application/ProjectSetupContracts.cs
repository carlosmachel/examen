namespace Examen.Orchestrator.Application;

public sealed class ProjectSetupRequest
{
    public required string WorkspacePath { get; init; }
    public IReadOnlyList<string> AgentTargets { get; init; } = ["all"];
    public string? ExplicitStack { get; init; }
    public bool WithMcp { get; init; }
    public bool Force { get; init; }
}

public sealed record LlmPreflightStatus(
    string Provider,
    string Model,
    string Auth,
    bool Ready,
    string Summary);

public sealed record ProjectSetupIssue(string Path, string Code, string Message);

public sealed record ProjectSetupOutcome(
    string WorkspaceRoot,
    string DefaultStateDir,
    string Mode,
    bool GitInitializedBySetup,
    bool InitialCommitCreatedBySetup,
    string DetectedStack,
    bool StackToolchainAvailable,
    string? ToolchainBinary,
    string VerificationNote,
    IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<string> UpdatedFiles,
    IReadOnlyList<string> SkippedFiles,
    IReadOnlyList<ProjectSetupIssue> McpIssues,
    LlmPreflightStatus LlmPreflight);
