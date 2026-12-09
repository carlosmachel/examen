using Factory.Core.Domain;

namespace Factory.Orchestrator.Engine;

public sealed record WorkflowTelemetryMetadata(
    StageExecutionMetadata? Coding = null,
    StageExecutionMetadata? Review = null);
