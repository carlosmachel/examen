# ADR-013: HITL Checkpoints in `Factory.Mcp` via MCP Elicitation (Human Confirmation Outside the Model)

- **Status:** Proposed
- **Date:** 2026-12-11
- **Related:** ADR-001, ADR-009, ADR-012 (partially supersedes section 4, "Anti-Bypass Defense")

## Context

ADR-012 protects the human-decision tools of `Factory.Mcp` with a `humanApprovalConfirmed: true` argument and a non-empty `actor`. The ADR-012 review surfaced two problems:

1. **Both values are filled in by the LLM itself.** The MCP client builds tool arguments from model output. A confused model, or one steered by prompt injection coming from the target repository, can send `humanApprovalConfirmed: true` and `actor: "carlos"` without any human having seen anything. The ADR-012 guard stops a well-behaved client that forgot to ask; it does not prove a human was involved.
2. **The autonomy ceiling can be bypassed.** `factory_resume` and `factory_request_changes` reset `AttemptCount` (`WorkItemContext.ResumeFromEscalation` and `RequestChanges`). An autonomous client can loop `run` → `EscalatedToHuman` → `resume` → `run` indefinitely and defeat `MaxAttempts = 3` (Bounded Autonomy, ADR-001), with unbounded token cost. The immediate fix (require `humanApprovalConfirmed` on these two tools as well) lands in ADR-012, but it inherits problem 1.

The MCP protocol has a primitive built for this: **elicitation**. During a tool call, the server sends `elicitation/create` to the client. The **host** (Claude Code, VS Code) shows a form directly to the user and returns `accept`, `decline` or `cancel`. The answer never goes through the model. The official C# SDK (`ModelContextProtocol` 2.4.1, already in use) exposes `McpServer.ElicitAsync`, `ClientCapabilities.Elicitation` (`form` and `url` modes) and, on the client side, `McpClientHandlers.ElicitationHandler` for tests.

## Decision

### 1. Covered tools
- The five human-decision tools from ADR-012: `factory_approve_spec`, `factory_accept`, `factory_reject`, `factory_request_changes` and `factory_resume`.
- `factory_smoke_test`: it is not an FSM decision, but it is the only tool that executes code written by the LLM on the host (`dotnet run` inside the worktree). The allowlist restricts the binary, not the code it runs, and `SafePathGuard` confines the working directory, not what the process does. The human must see and confirm the exact command before it runs. Full isolation remains the container sandbox (Milestone 5E).

### 2. Confirmation through `form` mode elicitation
- Before any FSM mutation (or, for `factory_smoke_test`, before starting the process), the tool calls `ElicitAsync` with a message that states **exactly** what is about to happen: work item, transition (`From -> To`) and the relevant side effect (e.g. `accept` with `merge: true` merges into `<branch>`; `reject` deletes the worktree and the `factory/<id>` branch; `resume` and `request_changes` reset the attempt counter; `smoke_test` shows the executable, arguments, working directory and timeout).
- The form requests two fields: `decision` (enum `approve` | `deny`) and `actor` (string, `minLength = 1`).
- The tool proceeds only with `Action = accept`, `decision = approve` and a non-empty `actor`. `decline`, `cancel`, `deny`, timeout or transport error must fail with `McpException` **without mutating the FSM** (and, for `factory_smoke_test`, without starting any process).
- The audited `actor` comes **from the form**, never from the tool arguments. It keeps the `mcp:` prefix (ADR-012), and the transition reason records the confirmation method (`HITL via elicitation`).

### 3. Clients without elicitation support: fail closed by default
- The server reads `ClientCapabilities.Elicitation.Form` from the session.
- Default mode `FACTORY_MCP_HITL_MODE=elicitation`: if the client does not support elicitation, the six tools must fail with a message pointing the human to a client with support or to `Factory.Cli`. No human decision is ever taken on the model's word.
- Mode `FACTORY_MCP_HITL_MODE=confirmation-flag` (explicit opt-in): falls back to the ADR-012 `humanApprovalConfirmed` guard, now on all six tools. The transition reason records `HITL via confirmation-flag`, so the audit trail distinguishes the two guarantees.
- The variable is read **once at server startup**. It lives in the MCP server configuration on the client side (a file owned by the human), out of reach of tool arguments. An unknown value must fail startup.

### 4. `url` mode (out-of-band): rejected for now
`url` elicitation sends the human to a page outside the host, which would protect even against a compromised host. It would require an HTTP listener in a local `stdio` server, with its own authentication and lifecycle. Deferred to a future ADR if `Factory.Mcp` gains an HTTP transport.

### 5. Boundaries
- Elicitation is a transport detail: it lives only in `src/Factory.Mcp` (e.g. `McpHumanConfirmation`). `Factory.Orchestrator.Application`, `Factory.Core` and `Factory.Cli` do not change.
- `ArchitectureBoundaryTests` keeps forbidding `ModelContextProtocol` outside `Factory.Mcp`.

## Consequences

- **Positive:**
  - Trust moves from the model to the host: approval is a human click in the client UI, not a boolean generated by the LLM.
  - `MaxAttempts = 3` becomes a real invariant again over MCP.
  - The audit trail records how each human decision was confirmed.
- **Trade-offs and limits:**
  - A host that answers `accept` automatically (a custom client or script) still bypasses the control. The threat model trusts the host the human chose and configured, not the model.
  - Uneven client support: Claude Code and VS Code (1.102+) support elicitation; Gemini CLI / Antigravity support is **unverified**. With fail-closed, users of a client without support decide through `Factory.Cli`, or turn on `confirmation-flag` knowing what they give up.
  - Every human decision gains one extra UI step (the form). This is the intended cost.

## Verification Criteria
1. `dotnet build SoftwareFactory.slnx --no-incremental` with **0 warnings** (`SonarAnalyzer.CSharp`, zero `#pragma`).
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green, with deterministic offline tests over real JSON-RPC (in-memory `McpClient` with a simulated `ElicitationHandler`), covering **each of the six tools**:
   - `accept` + `approve` + `actor` → transition applied, actor `mcp:<form actor>`, reason contains `HITL via elicitation`.
   - `decline`, `cancel`, `deny` and an empty `actor` → error and **unchanged** FSM (state, `AttemptCount`, evidence and history equal to before).
   - An `actor` sent in the tool arguments is **ignored** when elicitation is used.
   - Client without elicitation capability in default mode → error and unchanged FSM, even with `humanApprovalConfirmed: true`.
   - `confirmation-flag` mode: missing or `false` `humanApprovalConfirmed` → error and unchanged FSM on all six tools; `true` → transition with reason `HITL via confirmation-flag`.
   - Unknown `FACTORY_MCP_HITL_MODE` value → server startup fails.
   - The form message contains the work item, the transition and the tool's side effect.
   - `factory_smoke_test` declined or denied → no process is started (no log file created under `--state-dir/logs`).
   - Bypass regression: a client with no human (a handler that always declines) cannot leave `EscalatedToHuman` nor reset `AttemptCount`.
3. `ArchitectureBoundaryTests`: existing prohibitions unchanged (additions only).
