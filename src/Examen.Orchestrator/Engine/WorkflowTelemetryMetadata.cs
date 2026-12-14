using Examen.Core.Domain;

namespace Examen.Orchestrator.Engine;

public sealed record WorkflowTelemetryMetadata(
    StageExecutionMetadata? Coding = null,
    StageExecutionMetadata? Review = null);
