using System.ComponentModel;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Factory.Mcp.Tools;

[McpServerToolType]
public sealed class FactoryMcpTools
{
    private const string HumanConfirmationNote =
        "REQUIRES human confirmation: by default the server asks the human directly through an MCP form elicitation shown by the client " +
        "(clients without form elicitation must use Factory.Cli). Only when the server runs with FACTORY_MCP_HITL_MODE=confirmation-flag " +
        "must the caller pass humanApprovalConfirmed=true and the human actor name after explicit human approval.";

    private const string FlagActorDescription =
        "Only used when the server runs with FACTORY_MCP_HITL_MODE=confirmation-flag: non-empty human operator identifier (persisted with 'mcp:' prefix). " +
        "Ignored in the default elicitation mode, where the human types their name in the confirmation form.";

    private const string FlagConfirmedDescription =
        "Only used when the server runs with FACTORY_MCP_HITL_MODE=confirmation-flag: true only after the human operator explicitly approved this action. " +
        "Ignored in the default elicitation mode, where the server asks the human directly.";

    private readonly FactoryWorkItemApplicationService _workItemService;
    private readonly FactoryRunApplicationService _runService;
    private readonly FactorySmokeTestService _smokeTestService;
    private readonly McpHumanDecisionGate _decisionGate;
    private readonly McpServer? _server;

    // The SDK builds a tool instance per call from the request services, so 'server' is the request-scoped server:
    // the only one whose client capabilities are meaningful on 2026-07-28 (declared per request in '_meta').
    // A null server (direct construction outside an MCP request) has no capabilities and fails closed.
    public FactoryMcpTools(
        FactoryWorkItemApplicationService workItemService,
        FactoryRunApplicationService runService,
        FactorySmokeTestService smokeTestService,
        FactoryMcpHitlOptions hitlOptions,
        IWorkspaceIsolationManager isolationManager,
        McpServer? server = null)
    {
        _server = server;
        _workItemService = workItemService ?? throw new ArgumentNullException(nameof(workItemService));
        _runService = runService ?? throw new ArgumentNullException(nameof(runService));
        _smokeTestService = smokeTestService ?? throw new ArgumentNullException(nameof(smokeTestService));
        ArgumentNullException.ThrowIfNull(hitlOptions);
        _decisionGate = new McpHumanDecisionGate(hitlOptions.Mode, _workItemService, isolationManager);
    }

    [McpServerTool(Name = "factory_init", Destructive = false, ReadOnly = false, OpenWorld = false)]
    [Description("Validates Control/Data planes, paths, and verification targets, then registers a new work item in AwaitingSpecApproval (HITL Checkpoint 1).")]
    public Task<string> InitAsync(
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory (must be physically disjoint from workspacePath).")] string stateDir,
        [Description("Unique work item identifier (for example, 'WI-001').")] string workItemId,
        [Description("Concise human-readable title for the work item.")] string title,
        [Description("Workspace-relative Spec and ADR artifact paths.")] FactorySpecArtifacts artifacts,
        [Description("Optional targets, maxAttempts, and actor configuration.")] FactoryInitToolOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(artifacts);
            if (options?.MaxAttempts is < 1)
            {
                throw new FactoryInputValidationException($"'maxAttempts' must be a positive integer (got '{options.MaxAttempts}').");
            }

            var actor = McpHitlGuard.FormatActor(options?.Actor, required: false, "factory_init");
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
            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                title = outcome.WorkItem.Title,
                state = outcome.WorkItem.State,
                actor,
                specPath = outcome.WorkItem.SpecPath,
                adrPath = outcome.WorkItem.AdrPath,
                workspaceRoot = outcome.Planes.WorkspaceRoot,
                stateRoot = outcome.Planes.StateRoot,
                workItemsDirectory = outcome.Planes.WorkItemsDirectory,
                targets = outcome.WorkItem.VerificationTargets.Select(static t => new
                {
                    stack = t.Stack,
                    workingDirectory = t.WorkingDirectory,
                    label = t.DisplayLabel
                })
            });
        });
    }

    [McpServerTool(Name = "factory_approve_spec", Destructive = true, ReadOnly = false, OpenWorld = false)]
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
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_approve_spec", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate.ConfirmAsync(call, HitlDecisionMessages.ApproveSpec, cancellationToken).ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .ApproveSpecAsync(stateDir, workItemId, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = decision.Confirmation.AuditedActor,
                hitlConfirmation = decision.Confirmation.Method,
                isSpecApproved = item.IsSpecApproved
            });
        });
    }

    [McpServerTool(Name = "factory_run", Destructive = false, ReadOnly = false, OpenWorld = true)]
    [Description("Executes the bounded autonomous loop (Implementing -> Verifying -> Reviewing) inside an isolated Git worktree and returns structured status, evidence, and FinOps telemetry.")]
    public Task<string> RunAsync(
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to execute.")] string workItemId,
        [Description("Optional execution controls (useStub, skipReview, noWorktree, allowProtectedPaths, protectPaths, maxIterations, timeoutSeconds, verifyTimeoutSeconds).")] FactoryRunToolOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var effective = options ?? new FactoryRunToolOptions();
            var request = new RunWorkItemRequest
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

            var item = await _runService.RunAsync(request, progressRunner: null, cancellationToken).ConfigureAwait(false);
            return FactoryMcpJson.Serialize(FactoryMcpJson.CreateStatusPayload(item));
        });
    }

    [McpServerTool(Name = "factory_status", Destructive = false, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the structured JSON status of a work item, including FSM state, isolated worktree info, adversarial review summary, transition audit trail, and FinOps ExecutionHistory ledger.")]
    public Task<string> StatusAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to inspect.")] string workItemId,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var item = await _workItemService.GetStatusAsync(stateDir, workItemId, cancellationToken).ConfigureAwait(false);
            return FactoryMcpJson.Serialize(FactoryMcpJson.CreateStatusPayload(item));
        });
    }

    [McpServerTool(Name = "factory_diff", Destructive = false, ReadOnly = true, Idempotent = true, OpenWorld = false)]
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

            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                state = outcome.WorkItem.State,
                branchName = outcome.WorkItem.WorkspaceIsolation?.BranchName,
                worktreePath = outcome.WorkItem.WorkspaceIsolation?.WorktreePath,
                isActive = outcome.WorkItem.WorkspaceIsolation?.IsActive,
                statOnly,
                diff = outcome.DiffOutput
            });
        });
    }

    [McpServerTool(Name = "factory_smoke_test", Destructive = false, ReadOnly = false, OpenWorld = false)]
    [Description("Runs a controlled, zero-shell functional smoke test strictly inside an active isolated worktree (allowed only in AwaitingAcceptance or EscalatedToHuman, using an allowlisted executable such as 'dotnet', capped at 8 KB output with full log persisted under stateDir). It runs code written by the agent, so " + HumanConfirmationNote)]
    public Task<string> SmokeTestAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in AwaitingAcceptance or EscalatedToHuman with an active isolated worktree.")] string workItemId,
        [Description("Allowlisted bare executable name without path separators (default allowlist: 'dotnet'; extensible via FACTORY_MCP_ALLOWED_SMOKE_COMMANDS).")] string executable,
        [Description("Optional command shape: arguments (structured, never shell-interpolated), relativeWorkingDirectory (worktree-relative, defaults to '.') and timeoutSeconds (default: 30, maximum: 120).")] FactorySmokeTestToolOptions? options = null,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var plan = new SmokeTestPlan(executable, options?.Arguments, options?.RelativeWorkingDirectory, options?.TimeoutSeconds);
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_smoke_test", new(actor, humanApprovalConfirmed));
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
            return FactoryMcpJson.Serialize(FactoryMcpJson.CreateSmokeTestPayload(outcome, decision.Confirmation));
        });
    }

    [McpServerTool(Name = "factory_accept", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 2 acceptance (AwaitingAcceptance -> Accepted). Commits worktree changes to factory/<id> and optionally merges into the source branch. " + HumanConfirmationNote)]
    public Task<string> AcceptAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to accept.")] string workItemId,
        [Description(FlagActorDescription)] string? actor = null,
        [Description(FlagConfirmedDescription)] bool humanApprovalConfirmed = false,
        [Description("When true, merges the preserved factory/<id> branch directly into the current branch of the source repository.")] bool merge = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_accept", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Accept(item, merge), cancellationToken)
                .ConfigureAwait(false);
            var outcome = await _decisionGate.CreateAuditedService(decision)
                .AcceptAsync(stateDir, workItemId, merge, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                state = outcome.WorkItem.State,
                actor = decision.Confirmation.AuditedActor,
                hitlConfirmation = decision.Confirmation.Method,
                mergedIntoSource = outcome.MergedIntoSource,
                branchName = outcome.FinalizedIsolation?.BranchName,
                acceptedCommitSha = outcome.FinalizedIsolation?.AcceptedCommitSha,
                sourceRepositoryRoot = outcome.FinalizedIsolation?.SourceRepositoryRoot
            });
        });
    }

    [McpServerTool(Name = "factory_request_changes", Destructive = true, ReadOnly = false, OpenWorld = false)]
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
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_request_changes", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.RequestChanges(item, feedback), cancellationToken)
                .ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .RequestChangesAsync(stateDir, workItemId, feedback, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = decision.Confirmation.AuditedActor,
                hitlConfirmation = decision.Confirmation.Method,
                failedAttemptCount = item.FailedAttemptCount
            });
        });
    }

    [McpServerTool(Name = "factory_resume", Destructive = true, ReadOnly = false, OpenWorld = false)]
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
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_resume", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Resume(item, guidance, returnToSpecApproval), cancellationToken)
                .ConfigureAwait(false);
            var item = await _decisionGate.CreateAuditedService(decision)
                .ResumeAsync(stateDir, workItemId, guidance, returnToSpecApproval, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = decision.Confirmation.AuditedActor,
                hitlConfirmation = decision.Confirmation.Method,
                returnToSpecApproval
            });
        });
    }

    [McpServerTool(Name = "factory_reject", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Terminal human rejection (moves work item to Rejected and performs zero-residue cleanup of any active worktree and factory/<id> branch). " + HumanConfirmationNote)]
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
            var call = new HitlToolCall(_server, stateDir, workItemId, "factory_reject", new(actor, humanApprovalConfirmed));
            var decision = await _decisionGate
                .ConfirmAsync(call, item => HitlDecisionMessages.Reject(item, reason), cancellationToken)
                .ConfigureAwait(false);
            var outcome = await _decisionGate.CreateAuditedService(decision)
                .RejectAsync(stateDir, workItemId, reason, decision.Confirmation.AuditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                state = outcome.WorkItem.State,
                actor = decision.Confirmation.AuditedActor,
                hitlConfirmation = decision.Confirmation.Method,
                rolledBackBranch = outcome.RolledBackBranch
            });
        });
    }
}
