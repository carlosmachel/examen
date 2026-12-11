# ADR-013: HITL Checkpoints in `Factory.Mcp` via MCP Elicitation (Human Confirmation Outside the Model)

- **Status:** Accepted
- **Date:** 2026-12-11
- **Related:** ADR-001, ADR-009, ADR-012 (partially supersedes section 4, "Anti-Bypass Defense")

## Context

ADR-012 protects the human-decision tools of `Factory.Mcp` with a `humanApprovalConfirmed: true` argument and a non-empty `actor`. The ADR-012 review surfaced two problems:

1. **Both values are filled in by the LLM itself.** The MCP client builds tool arguments from model output. A confused model, or one steered by prompt injection coming from the target repository, can send `humanApprovalConfirmed: true` and `actor: "carlos"` without any human having seen anything. The ADR-012 guard stops a well-behaved client that forgot to ask; it does not prove a human was involved.
2. **The autonomy ceiling can be bypassed.** `factory_resume` and `factory_request_changes` reset `AttemptCount` (`WorkItemContext.ResumeFromEscalation` and `RequestChanges`). An autonomous client can loop `run` → `EscalatedToHuman` → `resume` → `run` indefinitely and defeat `MaxAttempts = 3` (Bounded Autonomy, ADR-001), with unbounded token cost. The immediate fix (require `humanApprovalConfirmed` on these two tools as well) lands in ADR-012, but it inherits problem 1.

The MCP protocol has a primitive built for this: **elicitation**, still part of the current revision (`2026-07-28`) in both `form` and `url` modes. During a tool call, the server asks the client for user input: up to `2025-11-25` as a server-to-client `elicitation/create` request; from `2026-07-28` through Multi Round-Trip Requests (MRTR, SEP-2322), where `tools/call` returns an `InputRequiredResult` and the client retries the call with `inputResponses` and the echoed `requestState`. The **host** (Claude Code, VS Code) shows a form directly to the user and returns `accept`, `decline` or `cancel`. The answer never goes through the model. The official C# SDK (`ModelContextProtocol` 2.4.1, already in use) supports both protocol eras: `McpServer.ElicitAsync` sends a legacy request or, when MRTR is negotiated (`McpServer.IsMrtrSupported`), suspends the handler and returns an `InputRequiredResult`, resuming it on the client's retry. It also exposes `ClientCapabilities.Elicitation` (`form` and `url`) and, on the client side, `McpClientHandlers.ElicitationHandler` for tests.

## Decision

### 1. Covered tools
- The five human-decision tools from ADR-012: `factory_approve_spec`, `factory_accept`, `factory_reject`, `factory_request_changes` and `factory_resume`.
- `factory_smoke_test`: it is not an FSM decision, but it is the only tool that executes code written by the LLM on the host (`dotnet run` inside the worktree). The allowlist restricts the binary, not the code it runs, and `SafePathGuard` confines the working directory, not what the process does. The human must see and confirm the exact command before it runs. Full isolation remains the container sandbox (Milestone 5E).

### 2. Confirmation through `form` mode elicitation
- Before any FSM mutation (or, for `factory_smoke_test`, before starting the process), the tool calls `ElicitAsync` with a message that states **exactly** what is about to happen:
  - FSM tools: work item, transition (`From -> To`) and the relevant side effect (e.g. `accept` with `merge: true` merges into `<branch>`; `reject` deletes the worktree and the `factory/<id>` branch; `resume` and `request_changes` reset the attempt counter).
  - `factory_smoke_test` (no FSM transition): work item, executable, arguments, working directory and timeout.
- The form requests two required fields: `decision` (enum `approve` | `deny`) and `actor` (string, `minLength = 1`). The server must also reject an `actor` that is empty after trimming whitespace.
- The tool proceeds only with `Action = accept`, `decision = approve` and a non-blank `actor`. `decline`, `cancel`, `deny`, a blank `actor`, cancellation of the request (client cancellation or closed transport) or a transport error must fail with `McpException` **without mutating the FSM** (and, for `factory_smoke_test`, without starting any process).
- The server never sets its own timer on an elicitation: the human answers at their own pace, and cancellation of the request counts as `cancel`.
- **Re-validate after the answer (TOCTOU):** between the question and the answer the work item may have changed (another client, the CLI). After an approved answer, the tool must reload the work item and proceed only if its state and transition history are the ones shown in the form (for `factory_smoke_test`: only if the work item is still in a state that allows the smoke test); otherwise it fails without mutating. This shrinks the race window from human think time to the interval between reload and `SaveAsync`; it does not close it (see Consequences).
- The audited `actor` comes **from the form**, never from the tool arguments. It keeps the `mcp:` prefix (ADR-012), and the transition reason records the confirmation method (`HITL via elicitation`).
- In `elicitation` mode the `humanApprovalConfirmed` and `actor` tool arguments stay optional in the tool schema, their descriptions state that they apply only in `confirmation-flag` mode, and their values are ignored.

### 3. Clients without elicitation support: fail closed by default
- The server checks form-mode elicitation support through the SDK's client capabilities for the current request (declared once at `initialize` up to `2025-11-25`; carried in each request's `_meta` from `2026-07-28`). It must never send an elicitation the client did not declare. A client that declares only `url` mode is treated as not supporting elicitation.
- Default mode `FACTORY_MCP_HITL_MODE=elicitation` (also used when the variable is unset): if the client does not support elicitation, the six tools must fail with a message pointing the human to a client with support or to `Factory.Cli`. No human decision is ever taken on the model's word.
- Mode `FACTORY_MCP_HITL_MODE=confirmation-flag` (explicit opt-in): falls back to the ADR-012 `humanApprovalConfirmed` guard, now on all six tools. The transition reason records `HITL via confirmation-flag`, so the audit trail distinguishes the two guarantees.
- The variable is read **once at server startup**. It lives in the MCP server configuration on the client side (a file owned by the human), out of reach of tool arguments. An unknown value must fail startup.

### 4. `url` mode (out-of-band): rejected for now
`url` elicitation sends the human to a page outside the host, which would protect even against a compromised host. It would require an HTTP listener in a local `stdio` server, with its own authentication and lifecycle. Deferred to a future ADR if `Factory.Mcp` gains an HTTP transport.

### 5. Protocol revisions and `requestState`
- Elicitation goes only through `McpServer.ElicitAsync`, so the SDK handles both eras (legacy request and MRTR). No hand-written `InputRequiredResult`.
- Under MRTR, `requestState` is **attacker-controlled input** (spec, MRTR server requirements). The confirmation must never be derived from it. With the SDK's in-process continuation (single `stdio` process) the decision lives in the suspended handler, not in the echoed state.
- If `Factory.Mcp` ever encodes its own `requestState` (e.g. a stateless HTTP transport), that state must be integrity-protected (HMAC or AEAD), bound to the work item, tool and transition, carry a short TTL, and be consumed at most once server-side. That change requires a new ADR.

### 6. Boundaries
- Elicitation is a transport detail: it lives only in `src/Factory.Mcp` (e.g. `McpHumanConfirmation`). `Factory.Orchestrator.Application`, `Factory.Core` and `Factory.Cli` do not change.
- `ArchitectureBoundaryTests` keeps forbidding `ModelContextProtocol` outside `Factory.Mcp`.

## Consequences

- **Positive:**
  - Trust moves from the model to the host: approval is a human click in the client UI, not a boolean generated by the LLM.
  - `MaxAttempts = 3` becomes a real invariant again over MCP.
  - The audit trail records how each human decision was confirmed.
- **Trade-offs and limits:**
  - A host that answers `accept` automatically (a custom client or script) still bypasses the control. The threat model trusts the host the human chose and configured, not the model.
  - Uneven client support: Claude Code and VS Code (1.102+) support elicitation; Antigravity (agy) is assumed to support it (operator's decision, 2026-12-11) and is confirmed during dogfooding. With fail-closed, users of a client without support decide through `Factory.Cli`, or turn on `confirmation-flag` knowing what they give up.
  - Every human decision gains one extra UI step (the form). This is the intended cost.
  - **Residual TOCTOU race (accepted risk):** `JsonFileWorkItemStore` is last-writer-wins (atomic temp-file rename, no version check). The post-answer revalidation removes the human-think-time window, but a write by another process between reload and `SaveAsync` can still be overwritten. For a local, single-operator tool this window (milliseconds) is accepted. Optimistic concurrency (a version on the work item and compare-and-swap in `IWorkItemStore`) changes `Factory.Core` and is deferred to a future ADR.

## Verification Criteria
1. `dotnet build SoftwareFactory.slnx --no-incremental` with **0 warnings** (`SonarAnalyzer.CSharp`, zero `#pragma`).
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green, with deterministic offline tests over real JSON-RPC (in-memory `McpClient` with a simulated `ElicitationHandler`), covering **each of the six tools**:
   - `accept` + `approve` + `actor` → transition applied, actor `mcp:<form actor>`, reason contains `HITL via elicitation`.
   - `decline`, `cancel`, `deny`, an empty `actor` and a whitespace-only `actor` → error and **unchanged** FSM (state, `AttemptCount`, evidence and history equal to before).
   - Request cancelled while the elicitation is pending (handler that cancels) and transport error (handler that throws) → error and unchanged FSM. No test depends on wall-clock time.
   - An `actor` sent in the tool arguments is **ignored** when elicitation is used.
   - The requested form schema has exactly the required fields `decision` (enum `approve` | `deny`) and `actor` (string, `minLength = 1`).
   - Client without elicitation capability in default mode → error, unchanged FSM and **zero** elicitation requests received by the client, even with `humanApprovalConfirmed: true`. Same result for a client that declares only `url` mode.
   - `FACTORY_MCP_HITL_MODE` unset → `elicitation` mode.
   - `confirmation-flag` mode: missing or `false` `humanApprovalConfirmed` → error and unchanged FSM on all six tools; `true` → transition with reason `HITL via confirmation-flag`.
   - Unknown `FACTORY_MCP_HITL_MODE` value → server startup fails.
   - The form message of each FSM tool contains the work item, the transition and the tool's side effect; the form message of `factory_smoke_test` contains the work item, executable, arguments, working directory and timeout.
   - Forged MRTR retry: a `tools/call` that arrives with `inputResponses` claiming `accept` + `approve` and/or a tampered `requestState`, without a matching pending elicitation from the server → no approval, unchanged FSM and no process started.
   - Both protocol eras: the approve and decline paths pass with a client negotiating `2025-11-25` (legacy `elicitation/create`) and with a client negotiating `2026-07-28` (MRTR `InputRequiredResult` + retry).
   - TOCTOU: if the work item changes between the question and the approved answer, the tool fails and does not mutate the FSM.
   - `factory_smoke_test` declined or denied → no process is started (no log file created under `--state-dir/logs`).
   - Bypass regression: a client with no human (a handler that always declines) cannot leave `EscalatedToHuman` nor reset `AttemptCount`.
3. `ArchitectureBoundaryTests`: existing prohibitions unchanged (additions only), plus a new guard: `src/Factory.Mcp` does not reference `InputRequiredResult`, `MrtrContext` or `RequestInputAsync` (elicitation only through `McpServer.ElicitAsync`).
4. `git diff` of the implementation touches no file under `src/Factory.Orchestrator/Application`, `src/Factory.Core` or `src/Factory.Cli`.
