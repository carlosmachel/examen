using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Factory.Mcp.Prompts;

[McpServerPromptType]
public static class FactoryMcpPrompts
{
    [McpServerPrompt(
        Name = "factory_grill_protocol",
        Title = "SoftwareFactory Grill Protocol (HITL Checkpoint 1)")]
    [Description("Guides an MCP client through the grounded, single-question SoftwareFactory Grill discovery workflow and stops at HITL Checkpoint 1.")]
    public static string GrillProtocol(
        [Description("High-level feature or bug-fix idea to refine into a Spec and ADR.")] string idea,
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory (must be physically disjoint from workspacePath).")] string stateDir,
        [Description("Optional work item ID (for example, WI-001).")] string? workItemId = null)
    {
        var effectiveId = string.IsNullOrWhiteSpace(workItemId) ? "<work-item-id>" : workItemId.Trim();
        var fileId = effectiveId.ToLowerInvariant();

        return $"""
            # SoftwareFactory Grill Protocol (HITL Checkpoint 1)

            You are facilitating the **Grill** discovery phase for a SoftwareFactory work item.

            - **Idea:** {idea}
            - **Workspace (Data Plane):** `{workspacePath}`
            - **State Dir (Control Plane):** `{stateDir}`
            - **Work Item ID:** `{effectiveId}`

            ## Mandatory Rules
            1. **Read the guides first:** Consult MCP resources `factory://guides/grill-spec-template` and `factory://guides/workflow-rules`.
            2. **Inspect before asking:** Read the target repository structure, existing ADRs, `AGENTS.md`, and `docs/CODING-STANDARDS.md` (if present) before asking the human any question. Never ask about facts already answered by the codebase.
            3. **One short, atomic question per turn:** Ask at most **one** focused question at a time in the user's language, offering a recommended default whenever reasonable.
            4. **Draft grounded artifacts:** Once requirements, scope, edge cases, and acceptance criteria are clear, write:
               - Spec: `docs/specs/{fileId}.md`
               - ADR: `docs/adr/{fileId}.md`
            5. **Register in SoftwareFactory (HITL 1):** Call `factory_init` with `workspacePath`, `stateDir`, `workItemId` (`{effectiveId}`), `title`, `specPath`, and `adrPath`.
            6. **STOP at HITL Checkpoint 1:** Present the Spec and ADR paths and a concise summary to the human operator. **NEVER** call `factory_approve_spec` until the human explicitly approves the Spec/ADR.
            """;
    }

    [McpServerPrompt(
        Name = "factory_acceptance_protocol",
        Title = "SoftwareFactory Acceptance Protocol (HITL Checkpoint 2)")]
    [Description("Guides an MCP client through evidence inspection, controlled worktree smoke testing, and explicit human sign-off at HITL Checkpoint 2.")]
    public static string AcceptanceProtocol(
        [Description("Work item ID waiting for human acceptance or escalation triage.")] string workItemId,
        [Description("Absolute path to the Control Plane state directory.")] string stateDir)
    {
        return $"""
            # SoftwareFactory Acceptance Protocol (HITL Checkpoint 2)

            You are assisting a human reviewer evaluating work item `{workItemId}` (state dir: `{stateDir}`).

            ## Mandatory Checklist
            1. **Inspect status & evidence:** Call `factory_status(stateDir: "{stateDir}", workItemId: "{workItemId}")` to inspect FSM state, isolated worktree metadata, deterministic verification evidence, adversarial review findings, and FinOps token/cost ledger.
            2. **Inspect exact changes:** Call `factory_diff(stateDir: "{stateDir}", workItemId: "{workItemId}", statOnly: true)` and then full `factory_diff` as needed to review every tracked and untracked change inside the isolated worktree.
            3. **Offer controlled functional smoke testing:** If the item is in `AwaitingAcceptance` or `EscalatedToHuman` with an active worktree, offer to run `factory_smoke_test` (allowlisted executables only, no shell, confined to the worktree, 8 KB output cap with full log saved under `{stateDir}/logs`).
            4. **Present a clear decision summary and STOP:** Summarize verification status, adversarial review warnings, diff highlights, and smoke-test results for the human operator.
            5. **Require explicit human confirmation:** NEVER call `factory_accept`, `factory_request_changes`, `factory_resume`, or `factory_reject` autonomously. Only invoke `factory_accept` (with `merge: true` if requested), `factory_request_changes`, `factory_resume`, `factory_reject`, or `factory_smoke_test` after explicit human sign-off. By default the server then asks the human directly through a confirmation form in the client; never answer that form on the human's behalf. Only if the server runs with `FACTORY_MCP_HITL_MODE=confirmation-flag` do you pass `humanApprovalConfirmed: true` and the human's `actor` name.
            """;
    }
}
