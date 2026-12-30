using System.ComponentModel;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Mcp.Runs;
using Examen.Orchestrator.Application;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Examen.Mcp.Tools;

[McpServerToolType]
public sealed class ExamenMcpTools
{
    private const string HumanConfirmationNote =
        "REQUIRES human confirmation: by default the server asks the human directly through an MCP form elicitation shown by the client " +
        "(clients without form elicitation must use Examen.Cli). Only when the server runs with EXAMEN_MCP_HITL_MODE=confirmation-flag " +
        "must the caller pass humanApprovalConfirmed=true and the human actor name after explicit human approval.";

    private const string FlagActorDescription =
        "Only used when the server runs with EXAMEN_MCP_HITL_MODE=confirmation-flag: non-empty human operator identifier (persisted with 'mcp:' prefix). " +
        "Ignored in the default elicitation mode, where the human types their name in the confirmation form.";

    private const string FlagConfirmedDescription =
        "Only used when the server runs with EXAMEN_MCP_HITL_MODE=confirmation-flag: true only after the human operator explicitly approved this action. " +
        "Ignored in the default elicitation mode, where the server asks the human directly.";

    private readonly ExamenWorkItemApplicationService _workItemService;
    private readonly ExamenRunApplicationService _runService;
    private readonly ExamenSmokeTestService _smokeTestService;
    private readonly McpHumanDecisionGate _decisionGate;
    private readonly McpBackgroundRunManager _runManager;
    private readonly McpServer? _server;

    // The SDK builds a tool instance per call from the request services, so 'server' is the request-scoped server:
    // the only one whose client capabilities are meaningful on 2026-07-28 (declared per request in '_meta').
    // A null server (direct construction outside an MCP request) has no capabilities and fails closed.
    public ExamenMcpTools(
        ExamenWorkItemApplicationService workItemService,
        ExamenRunApplicationService runService,
        ExamenSmokeTestService smokeTestService,
        ExamenMcpHitlOptions hitlOptions,
        IWorkspaceIsolationManager isolationManager,
        McpBackgroundRunManager? runManager = null,
        McpServer? server = null)
    {
        _server = server;
        _workItemService = workItemService ?? throw new ArgumentNullException(nameof(workItemService));
        _runService = runService ?? throw new ArgumentNullException(nameof(runService));
        _smokeTestService = smokeTestService ?? throw new ArgumentNullException(nameof(smokeTestService));
        ArgumentNullException.ThrowIfNull(hitlOptions);
        _decisionGate = new McpHumanDecisionGate(hitlOptions.Mode, _workItemService, isolationManager);

        // Direct construction (outside the host) gets a private registry; inside the host the singleton is shared
        // with examen_run_start so synchronous and background runs exclude each other.
        _runManager = runManager ?? new McpBackgroundRunManager(_runService);
    }

    [McpServerTool(Name = "examen_init", Destructive = false, ReadOnly = false, OpenWorld = false)]
    [Description("Validates Control/Data planes, paths, and verification targets, then registers a new work item in AwaitingSpecApproval (HITL Checkpoint 1).")]
    public Task<string> InitAsync(
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory (must be physically disjoint from workspacePath).")] string stateDir,
        [Description("Unique work item identifier (for example, 'WI-001').")] string workItemId,
        [Description("Concise human-readable title for the work item.")] string title,
        [Description("Workspace-relative Spec and ADR artifact paths.")] ExamenSpecArtifacts artifacts,
        [Description("Optional targets, maxAttempts, and actor configuration.")] ExamenInitToolOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(artifacts);
            if (options?.MaxAttempts is < 1)
            {
                throw new ExamenInputValidationException($"'maxAttempts' must be a positive integer (got '{options.MaxAttempts}').");
            }

            var actor = McpHitlGuard.FormatActor(options?.Actor, required: false, "examen_init");
            var request = new InitWorkItemRequest
            {
                WorkspacePath = workspacePath,
                StateDir = stateDir,
                WorkItemId = workItemId,
                Title = title,
                SpecPath = artifacts.SpecPath,
                AdrPath = artifacts.AdrPath,
                RawTargets = options?.Targets,
                MaxAttempts = options?.MaxAttempts ?? WorkItemContext.DefaultMaxAttempts,
                Actor = actor
            };

            var outcome = await _workItemService.InitAsync(request, cancellationToken).ConfigureAwait(false);
            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateInitPayload(outcome, actor));
        });
    }

    [McpServerTool(Name = "examen_approve_spec", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 1 approval (AwaitingSpecApproval -> Implementing). " + HumanConfirmationNote)]
    public Task<string> ApproveSpecAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to approve.")] string workItemId,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_approve_spec", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate.ConfirmAsync(call, HitlDecisionMessages.ApproveSpec, cancellationToken).ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .ApproveSpecAsync(stateDir, workItemId, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateApproveSpecPayload(item, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "examen_run", Destructive = false, ReadOnly = false, OpenWorld = true)]
    [Description("Executes the bounded autonomous loop (Implementing -> Verifying -> Reviewing) inside an isolated Git worktree and returns structured status, evidence, and FinOps telemetry. Reports notifications/progress when the client sends a progressToken. For runs longer than the client's tool-call timeout, use examen_run_start instead.")]
    public Task<string> RunAsync(
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to execute.")] string workItemId,
        [Description(RunOptionsDescription)] ExamenRunToolOptions? options = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var request = CreateRunRequest(workspacePath, stateDir, workItemId, options);
            await using var slot = _runManager.EnterSynchronousRun(stateDir, workItemId);

            var reporter = new McpProgressReporter(progress);
            reporter.Report($"examen_run started for work item '{workItemId}'.");
            var item = await _runService
                .RunAsync(request, execute => execute(reporter), cancellationToken)
                .ConfigureAwait(false);
            reporter.Report($"examen_run finished for work item '{item.Id}' in state '{item.State}'.");

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateStatusPayload(item));
        });
    }

    internal const string RunOptionsDescription =
        "Optional execution controls (useStub, skipReview, noWorktree, allowProtectedPaths, protectPaths, maxIterations, timeoutSeconds, verifyTimeoutSeconds).";

    internal static RunWorkItemRequest CreateRunRequest(
        string workspacePath,
        string stateDir,
        string workItemId,
        ExamenRunToolOptions? options)
    {
        var effective = options ?? new ExamenRunToolOptions();
        return new RunWorkItemRequest
        {
            WorkspacePath = workspacePath,
            StateDir = stateDir,
            WorkItemId = workItemId,
            UseStub = effective.UseStub,
            SkipReview = effective.SkipReview,
            NoWorktree = effective.NoWorktree,
            AllowProtectedPaths = effective.AllowProtectedPaths,
            ProtectPaths = effective.ProtectPaths,
            MaxIterations = effective.MaxIterations,
            AgentTimeoutSeconds = effective.TimeoutSeconds,
            VerifyTimeoutSeconds = effective.VerifyTimeoutSeconds
        };
    }

    [McpServerTool(Name = "examen_status", Destructive = false, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the structured JSON status of a work item, including FSM state, isolated worktree info, adversarial review summary, transition audit trail, and FinOps ExecutionHistory ledger.")]
    public Task<string> StatusAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to inspect.")] string workItemId,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var item = await _workItemService.GetStatusAsync(stateDir, workItemId, cancellationToken).ConfigureAwait(false);
            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateStatusPayload(item));
        });
    }

    [McpServerTool(Name = "examen_diff", Destructive = false, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the real Git diff (tracked and untracked changes) for the work item's isolated worktree or accepted branch.")]
    public Task<string> DiffAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to diff.")] string workItemId,
        [Description("When true, returns a concise --stat file summary instead of full patch hunks.")] bool statOnly = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var outcome = await _workItemService
                .GetDiffAsync(stateDir, workItemId, statOnly, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateDiffPayload(outcome, statOnly));
        });
    }

    [McpServerTool(Name = "examen_smoke_test", Destructive = false, ReadOnly = false, OpenWorld = false)]
    [Description("Runs a controlled, zero-shell functional smoke test strictly inside an active isolated worktree (allowed only in AwaitingAcceptance or EscalatedToHuman, using an allowlisted executable such as 'dotnet', capped at 8 KB output with full log persisted under stateDir). It runs code written by the agent, so " + HumanConfirmationNote)]
    public Task<string> SmokeTestAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in AwaitingAcceptance or EscalatedToHuman with an active isolated worktree.")] string workItemId,
        [Description("Allowlisted bare executable name without path separators (default allowlist: 'dotnet'; extensible via EXAMEN_MCP_ALLOWED_SMOKE_COMMANDS).")] string executable,
        [Description("Optional command shape: arguments (structured, never shell-interpolated), relativeWorkingDirectory (worktree-relative, defaults to '.') and timeoutSeconds (default: 30, maximum: 120).")] ExamenSmokeTestToolOptions? options = null,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var plan = new SmokeTestPlan(executable, options?.Arguments, options?.RelativeWorkingDirectory, options?.TimeoutSeconds);
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_smoke_test", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.SmokeTest(item, plan), cancellationToken)
                .ConfigureAwait(false);

            // The service reloads the work item and re-checks the allowed states before starting any process,
            // which is the post-answer revalidation ADR-013 requires for the smoke test.
            var request = new SmokeTestRequest
            {
                StateDir = stateDir,
                WorkItemId = workItemId,
                Executable = plan.Executable,
                Arguments = plan.Arguments,
                RelativeWorkingDirectory = plan.RelativeWorkingDirectory,
                TimeoutSeconds = plan.TimeoutSeconds
            };

            var outcome = await _smokeTestService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateSmokeTestPayload(outcome, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "examen_accept", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 2 acceptance (AwaitingAcceptance -> Accepted). Commits worktree changes to examen/<id> and optionally merges into the source branch. " + HumanConfirmationNote)]
    public Task<string> AcceptAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to accept.")] string workItemId,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        [Description("When true, merges the preserved examen/<id> branch directly into the current branch of the source repository.")] bool merge = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_accept", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Accept(item, merge), cancellationToken)
                .ConfigureAwait(false);
            var outcome = await _decisionGate.CreateAuditedService(decision)
                .AcceptAsync(stateDir, workItemId, merge, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateAcceptPayload(outcome, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "examen_request_changes", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 2 decision: returns an AwaitingAcceptance work item to Implementing with human feedback and reset attempt count. " + HumanConfirmationNote)]
    public Task<string> RequestChangesAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to return to Implementing.")] string workItemId,
        [Description("Actionable human feedback describing required changes.")] string feedback,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_request_changes", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.RequestChanges(item, feedback), cancellationToken)
                .ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .RequestChangesAsync(stateDir, workItemId, feedback, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateRequestChangesPayload(item, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "examen_resume", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Human escalation decision: resumes an EscalatedToHuman work item with human guidance (returning to Implementing or AwaitingSpecApproval) and resets the attempt count. " + HumanConfirmationNote)]
    public Task<string> ResumeAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in EscalatedToHuman state.")] string workItemId,
        [Description("Human guidance to unblock the next attempt or spec revision.")] string guidance,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        [Description("When true, returns the work item to AwaitingSpecApproval (HITL 1) instead of Implementing.")] bool returnToSpecApproval = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_resume", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Resume(item, guidance, returnToSpecApproval), cancellationToken)
                .ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .ResumeAsync(stateDir, workItemId, guidance, returnToSpecApproval, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateResumePayload(item, decision.Confirmation, returnToSpecApproval));
        });
    }

    [McpServerTool(Name = "examen_reject", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Terminal human rejection from any rejectable state (moves work item to Rejected and performs zero-residue cleanup of any active worktree and examen/<id> branch). " + HumanConfirmationNote)]
    public Task<string> RejectAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to reject.")] string workItemId,
        [Description("Human reason for rejecting the work item.")] string reason,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_reject", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Reject(item, reason), cancellationToken)
                .ConfigureAwait(false);
            var outcome = await _decisionGate.CreateAuditedService(decision)
                .RejectAsync(stateDir, workItemId, reason, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateRejectPayload(outcome, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "examen_reopen_spec", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Human decision: returns an autonomous work item to AwaitingSpecApproval, resets its failed-attempt counter, revokes Spec approval, and optionally discards its active worktree while preserving source Spec/ADR files. " + HumanConfirmationNote)]
    public Task<string> ReopenSpecAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in Implementing, Verifying, or Reviewing.")] string workItemId,
        [Description("Human reason for returning the work item to Spec approval.")] string reason,
        [Description("When true, deletes the active worktree and examen/<id> branch but keeps source Spec/ADR files.")] bool discardWorktree = false,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "examen_reopen_spec", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.ReopenSpec(item, reason, discardWorktree), cancellationToken)
                .ConfigureAwait(false);
            var outcome = await _decisionGate.CreateAuditedService(decision)
                .ReopenSpecAsync(stateDir, workItemId, reason, discardWorktree, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return ExamenMcpJson.Serialize(ExamenMcpJson.CreateReopenSpecPayload(outcome, decision.Confirmation));
        });
    }
}
