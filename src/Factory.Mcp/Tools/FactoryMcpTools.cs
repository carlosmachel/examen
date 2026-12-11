using System.ComponentModel;
using Factory.Core.Domain;
using Factory.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Factory.Mcp.Tools;

[McpServerToolType]
public sealed class FactoryMcpTools
{
    private readonly FactoryWorkItemApplicationService _workItemService;
    private readonly FactoryRunApplicationService _runService;
    private readonly FactorySmokeTestService _smokeTestService;

    public FactoryMcpTools(
        FactoryWorkItemApplicationService workItemService,
        FactoryRunApplicationService runService,
        FactorySmokeTestService smokeTestService)
    {
        _workItemService = workItemService ?? throw new ArgumentNullException(nameof(workItemService));
        _runService = runService ?? throw new ArgumentNullException(nameof(runService));
        _smokeTestService = smokeTestService ?? throw new ArgumentNullException(nameof(smokeTestService));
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
    [Description("HITL Checkpoint 1 approval (AwaitingSpecApproval -> Implementing). REQUIRES explicit prior human confirmation: pass humanApprovalConfirmed=true and the human actor name.")]
    public Task<string> ApproveSpecAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to approve.")] string workItemId,
        [Description("Non-empty human operator identifier (persisted with 'mcp:' prefix).")] string actor,
        [Description("MUST be true only after the human operator has explicitly reviewed and approved the Spec and ADR.")] bool humanApprovalConfirmed,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(humanApprovalConfirmed, actor, "factory_approve_spec");
            var item = await _workItemService
                .ApproveSpecAsync(stateDir, workItemId, auditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = auditedActor,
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
    [Description("Runs a controlled, zero-shell functional smoke test strictly inside an active isolated worktree (allowed only in AwaitingAcceptance or EscalatedToHuman, using an allowlisted executable such as 'dotnet', capped at 8 KB output with full log persisted under stateDir).")]
    public Task<string> SmokeTestAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in AwaitingAcceptance or EscalatedToHuman with an active isolated worktree.")] string workItemId,
        [Description("Allowlisted bare executable name without path separators (default allowlist: 'dotnet'; extensible via FACTORY_MCP_ALLOWED_SMOKE_COMMANDS).")] string executable,
        [Description("Optional structured command-line arguments passed via ProcessStartInfo.ArgumentList (never shell-interpolated).")] string[]? arguments = null,
        [Description("Optional worktree-relative subdirectory in which to run the command (defaults to '.').")] string? relativeWorkingDirectory = null,
        [Description("Optional timeout in seconds (default: 30, maximum: 120).")] int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var request = new SmokeTestRequest
            {
                StateDir = stateDir,
                WorkItemId = workItemId,
                Executable = executable,
                Arguments = arguments,
                RelativeWorkingDirectory = relativeWorkingDirectory,
                TimeoutSeconds = timeoutSeconds
            };

            var outcome = await _smokeTestService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            return FactoryMcpJson.Serialize(FactoryMcpJson.CreateSmokeTestPayload(outcome));
        });
    }

    [McpServerTool(Name = "factory_accept", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 2 acceptance (AwaitingAcceptance -> Accepted). Commits worktree changes to factory/<id> and optionally merges into the source branch. REQUIRES explicit prior human confirmation: pass humanApprovalConfirmed=true and the human actor name.")]
    public Task<string> AcceptAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to accept.")] string workItemId,
        [Description("Non-empty human operator identifier (persisted with 'mcp:' prefix).")] string actor,
        [Description("MUST be true only after the human operator has explicitly reviewed evidence and approved acceptance.")] bool humanApprovalConfirmed,
        [Description("When true, merges the preserved factory/<id> branch directly into the current branch of the source repository.")] bool merge = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(humanApprovalConfirmed, actor, "factory_accept");
            var outcome = await _workItemService
                .AcceptAsync(stateDir, workItemId, merge, auditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                state = outcome.WorkItem.State,
                actor = auditedActor,
                mergedIntoSource = outcome.MergedIntoSource,
                branchName = outcome.FinalizedIsolation?.BranchName,
                acceptedCommitSha = outcome.FinalizedIsolation?.AcceptedCommitSha,
                sourceRepositoryRoot = outcome.FinalizedIsolation?.SourceRepositoryRoot
            });
        });
    }

    [McpServerTool(Name = "factory_request_changes", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("HITL Checkpoint 2 decision: returns an AwaitingAcceptance work item to Implementing with human feedback and reset attempt count. REQUIRES explicit prior human confirmation: pass humanApprovalConfirmed=true and the human actor name.")]
    public Task<string> RequestChangesAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to return to Implementing.")] string workItemId,
        [Description("Actionable human feedback describing required changes.")] string feedback,
        [Description("Non-empty human operator identifier (persisted with 'mcp:' prefix).")] string actor,
        [Description("MUST be true only after the human operator has explicitly asked for changes (this resets the attempt count).")] bool humanApprovalConfirmed,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(humanApprovalConfirmed, actor, "factory_request_changes");
            var item = await _workItemService
                .RequestChangesAsync(stateDir, workItemId, feedback, auditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = auditedActor,
                attemptCount = item.AttemptCount
            });
        });
    }

    [McpServerTool(Name = "factory_resume", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Human escalation decision: resumes an EscalatedToHuman work item with human guidance (returning to Implementing or AwaitingSpecApproval) and resets the attempt count. REQUIRES explicit prior human confirmation: pass humanApprovalConfirmed=true and the human actor name.")]
    public Task<string> ResumeAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier in EscalatedToHuman state.")] string workItemId,
        [Description("Human guidance to unblock the next attempt or spec revision.")] string guidance,
        [Description("Non-empty human operator identifier (persisted with 'mcp:' prefix).")] string actor,
        [Description("MUST be true only after the human operator has explicitly provided the guidance and approved resuming (this resets the attempt count).")] bool humanApprovalConfirmed,
        [Description("When true, returns the work item to AwaitingSpecApproval (HITL 1) instead of Implementing.")] bool returnToSpecApproval = false,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(humanApprovalConfirmed, actor, "factory_resume");
            var item = await _workItemService
                .ResumeAsync(stateDir, workItemId, guidance, returnToSpecApproval, auditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = item.Id,
                state = item.State,
                actor = auditedActor,
                returnToSpecApproval
            });
        });
    }

    [McpServerTool(Name = "factory_reject", Destructive = true, ReadOnly = false, OpenWorld = false)]
    [Description("Terminal human rejection (moves work item to Rejected and performs zero-residue cleanup of any active worktree and factory/<id> branch). REQUIRES explicit prior human confirmation: pass humanApprovalConfirmed=true and the human actor name.")]
    public Task<string> RejectAsync(
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to reject.")] string workItemId,
        [Description("Human reason for rejecting the work item.")] string reason,
        [Description("Non-empty human operator identifier (persisted with 'mcp:' prefix).")] string actor,
        [Description("MUST be true only after the human operator has explicitly confirmed rejection and worktree/branch deletion.")] bool humanApprovalConfirmed,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(humanApprovalConfirmed, actor, "factory_reject");
            var outcome = await _workItemService
                .RejectAsync(stateDir, workItemId, reason, auditedActor, cancellationToken)
                .ConfigureAwait(false);

            return FactoryMcpJson.Serialize(new
            {
                workItemId = outcome.WorkItem.Id,
                state = outcome.WorkItem.State,
                actor = auditedActor,
                rolledBackBranch = outcome.RolledBackBranch
            });
        });
    }
}
