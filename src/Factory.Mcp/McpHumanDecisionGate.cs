using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Factory.Mcp;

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

// Single entry point of the six HITL tools: confirm with the human first, then hand out an application service
// whose store re-validates the work item against what the human saw and records the confirmation method.
internal sealed class McpHumanDecisionGate
{
    private readonly FactoryMcpHitlMode _mode;
    private readonly FactoryWorkItemApplicationService _previewService;
    private readonly IWorkspaceIsolationManager _isolationManager;

    public McpHumanDecisionGate(
        FactoryMcpHitlMode mode,
        FactoryWorkItemApplicationService previewService,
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

        if (_mode == FactoryMcpHitlMode.ConfirmationFlag)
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

    public FactoryWorkItemApplicationService CreateAuditedService(HumanDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return new FactoryWorkItemApplicationService(
            _isolationManager,
            workItemsDirectory => new HitlAuditedWorkItemStore(
                new JsonFileWorkItemStore(workItemsDirectory),
                decision.Baseline,
                decision.Confirmation.Method,
                decision.ToolName));
    }
}
