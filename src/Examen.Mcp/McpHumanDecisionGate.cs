using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Examen.Mcp;

internal sealed record HitlToolCall(
    McpServer? Server,
    string StateDir,
    string WorkItemId,
    string ToolName,
    FlagConfirmationArguments FlagArguments);

internal sealed record HumanDecision(
    HumanConfirmation Confirmation,
    WorkItemDecisionBaseline? Baseline,
    string ToolName);

// Single entry point of the seven HITL tools: confirm with the human first, then hand out an application service
// whose store re-validates the work item against what the human saw and records the confirmation method.
internal sealed class McpHumanDecisionGate
{
    private readonly ExamenMcpHitlMode _mode;
    private readonly ExamenWorkItemApplicationService _previewService;
    private readonly IWorkspaceIsolationManager _isolationManager;

    public McpHumanDecisionGate(
        ExamenMcpHitlMode mode,
        ExamenWorkItemApplicationService previewService,
        IWorkspaceIsolationManager isolationManager)
    {
        _mode = mode;
        _previewService = previewService ?? throw new ArgumentNullException(nameof(previewService));
        _isolationManager = isolationManager ?? throw new ArgumentNullException(nameof(isolationManager));
    }

    public async Task<HumanDecision> ConfirmAsync(
        HitlToolCall call,
        Func<WorkItemContext, string> describe,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(describe);

        if (_mode == ExamenMcpHitlMode.ConfirmationFlag)
        {
            return new HumanDecision(McpHumanConfirmation.ConfirmByFlag(call.FlagArguments, call.ToolName), null, call.ToolName);
        }

        McpHumanConfirmation.EnsureFormElicitationSupported(call.Server, call.ToolName);
        var shown = await _previewService
            .GetStatusAsync(call.StateDir, call.WorkItemId, cancellationToken)
            .ConfigureAwait(false);
        var message = describe(shown);
        var baseline = WorkItemDecisionBaseline.Capture(shown);

        var confirmation = await McpHumanConfirmation
            .ConfirmByElicitationAsync(call.Server!, message, call.ToolName, cancellationToken)
            .ConfigureAwait(false);
        return new HumanDecision(confirmation, baseline, call.ToolName);
    }

    public ExamenWorkItemApplicationService CreateAuditedService(HumanDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return new ExamenWorkItemApplicationService(
            _isolationManager,
            workItemsDirectory => new HitlAuditedWorkItemStore(
                new JsonFileWorkItemStore(workItemsDirectory),
                decision.Baseline,
                decision.Confirmation.Method,
                decision.ToolName));
    }
}
