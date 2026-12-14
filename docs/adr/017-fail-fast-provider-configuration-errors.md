# ADR-017: Fail Fast on Deterministic Provider Configuration and Authentication Errors

- **Status:** Accepted
- **Date:** 2026-12-14
- **Related:** ADR-001 (Base Flow and Topology), ADR-008 (Multi-Provider LLM Registry), ADR-009 (Adversarial Review Agent), ADR-011 (OpenTelemetry & FinOps), ADR-015 (Verify on Budget Exhaustion), Issue #12

## Context

During a real field pilot running `Examen` against Azure OpenAI, an active Azure CLI subscription switch caused `DefaultAzureCredential` to send a token from the wrong Microsoft Entra tenant, resulting in a deterministic HTTP `400` tenant-mismatch error.

Because `NativeLlmCodingAgent` and `NativeReviewAgent` collapse every non-cancellation exception into `AgentStopReason.Failed`, `WorkflowEngine` treated this broken environment identically to a code-generation or review failure:

- In `Implementing`, `WorkflowEngine` transitioned through `Verifying`, called `RecordVerificationFailure` (`FailedAttemptCount++`), and retried the same deterministic error 3 times in ~4.8 seconds, exhausting `MaxAttempts = 3` and falsely escalating the work item to `EscalatedToHuman`.
- In `Reviewing`, the same flaw is even more costly: if the review role (`EXAMEN_REVIEW_LLM_*`) has an expired credential or invalid deployment, `RecordReviewRejected` discards verified `Evidence`, increments `FailedAttemptCount`, and sends the work item back to `Implementing` to re-run coding and verification.

Environment and credential failures are properties of the invocation, not defects of the work item. Burning `MaxAttempts` on them creates false human escalations, destroys verified progress, and forces an unnecessary `resume` flow. Establishing a deterministic provider-configuration stop reason in `Examen.Core` also prepares the exact boundary future Class B external CLI adapters (Issue #17) will use when a CLI binary is missing or unauthenticated.

## Decision

1. **Domain Contract (`Examen.Core.Domain`):**
   - Add `AgentStopReason.ConfigurationError` to represent deterministic provider authentication, authorization, or configuration failures.
   - Add `ProviderConfigurationException` in `Examen.Core.Domain` carrying structured diagnostic properties (`Role`, `Provider`, `Model`, sanitized `Endpoint`) and an actionable message. `Examen.Core` and `Examen.Orchestrator.Engine` must remain free of any LLM SDK or HTTP client dependency.
   - Extend `StageExecutionMetadata` with an optional, backward-compatible `string? Endpoint = null` parameter. `ExamenRunApplicationService` must populate `Endpoint` using a sanitized `scheme://host[:port][path]` representation that strips any userinfo, query string, or fragment.

2. **Deterministic Error Classification (`Examen.Agents`):**
   - Introduce `LlmProviderErrorClassifier` in `Examen.Agents/Providers/` and use it in both `NativeLlmCodingAgent` and `NativeReviewAgent` when handling non-cancellation exceptions (walking the exception, its `InnerException` chain, and `AggregateException.InnerExceptions`).
   - The classifier must map the following to `AgentStopReason.ConfigurationError`:
     - `LlmConfigurationException`;
     - `Azure.Identity.AuthenticationFailedException` and `Azure.Identity.CredentialUnavailableException`;
     - `System.ClientModel.ClientResultException`, `Azure.RequestFailedException`, or `HttpRequestException` with HTTP status **`401`**, **`403`**, or **`404`**;
     - HTTP status **`400` only** when the exception message or raw HTTP response content contains a deterministic authentication, tenant, or configuration marker (`AADSTS`, `tenant`, `AuthenticationTypeDisabled`, `InvalidAuthenticationToken`, `invalid_api_key`, `DeploymentNotFound`, `model_not_found`, `unsupported_api_version`, `api-version`, `SubscriptionNotFound`, `AccountNotFound` — case-insensitive).
   - The classifier must **never** classify HTTP `429` (rate limit), `5xx` (transient server errors), generic `400` or prompt/payload errors (`context_length_exceeded`, `content_filter`, malformed tool calls), or malformed JSON verdicts from `NativeReviewAgent` as `ConfigurationError`; all of those must remain `AgentStopReason.Failed`.

3. **Fail-Fast Semantics in `WorkflowEngine` (`Examen.Orchestrator.Engine`):**
   - When `ICodingAgent.ExecuteAsync` returns `AgentStopReason.ConfigurationError` (regardless of `Succeeded`):
     - `WorkflowEngine` must **not** call `BeginVerification`, `RecordVerificationFailure`, or `IBuildVerifier.VerifyAsync`;
     - `WorkItemContext.State` must remain `Implementing`, `FailedAttemptCount` must not increment, and `LastFailureReason` must remain unchanged;
     - `WorkflowEngine` must still record the `ExecutionTelemetryRecord` (`Succeeded = false`, `StopReason = AgentStopReason.ConfigurationError`, `Provider`, `Model`, duration, and any tokens), persist via `_store.SaveAsync`, and immediately abort the loop by throwing `ProviderConfigurationException`.
   - When `IReviewAgent.ReviewAsync` returns `AgentStopReason.ConfigurationError` (regardless of `IsApproved`/`Succeeded`):
     - `WorkflowEngine` must **not** call `RecordReviewRejected` or `RecordReviewApproved`;
     - `WorkItemContext.State` must remain `Reviewing`, `Evidence` must remain intact, `FailedAttemptCount` must not increment, and `LastFailureReason` must remain unchanged;
     - `WorkflowEngine` must still record the `ExecutionTelemetryRecord`, persist via `_store.SaveAsync`, and immediately abort the loop by throwing `ProviderConfigurationException`.
   - No new `WorkItemState` or transition is added. All ADR-015 rules for `MaxIterationsReached`, `TimedOut`, `Cancelled`, and `Failed` remain unchanged.

4. **Actionable, Secret-Safe Diagnostics & Surface Mapping:**
   - The `ProviderConfigurationException` message must state the failing stage/role (`coding` or `review`), `provider`, `model`, sanitized `endpoint` (when configured), the sanitized underlying cause, and confirm that work item state and `FailedAttemptCount` were preserved so the operator can fix credentials/configuration and re-run.
   - Diagnostic messages and persisted telemetry summaries must **never** contain API keys, `Bearer` tokens, or URL credentials/query parameters; obvious secret patterns (such as `Bearer <token>` or `api-key` values) appearing in raw SDK messages must be redacted.
   - `ExamenCliApp` must catch `ProviderConfigurationException` alongside `LlmConfigurationException`, writing `[CONFIGURATION ERROR] ...` to `stderr` and returning `CliExitCodes.ConfigurationError` (`4`).
   - `McpHitlGuard.ExecuteSafelyAsync` must catch `ProviderConfigurationException` alongside `LlmConfigurationException` and surface it as an `McpException`.

## Consequences

- **Positive:** Broken credentials, wrong Entra tenants, missing RBAC, or nonexistent deployments fail on the first call with clear remediation guidance instead of burning `MaxAttempts` or triggering false escalations.
- **Positive:** Verified work in `Reviewing` is preserved when the review provider is misconfigured; fixing the environment and re-running resumes immediately from `Reviewing` without re-running coding or tests.
- **Positive:** Establishes a provider-agnostic `ConfigurationError` contract ready for future Class B external CLI adapters (Issue #17).
- **Trade-off:** HTTP `404` is treated as deterministic configuration failure (in Azure OpenAI / OpenAI-compatible APIs, `404` indicates missing deployment/model or invalid path). If a transient proxy misrouting ever returns `404`, the operator re-runs once the route recovers without losing state.
- **Trade-off:** HTTP `400` classification relies on explicit auth/tenant/config markers so prompt/context `400` errors are never misclassified; an unrecognized provider-specific `400` auth message safely falls back to existing `Failed` behavior rather than causing false positives.
- **Deferred:** `NativeGrillAgent` (already single-turn interactive without an autonomous retry loop); backoff/retry policies for `429`/`5xx`; Class B CLI auth/exit-code classification (Issue #17).

## Verification Criteria

1. `dotnet build Examen.slnx --no-incremental` succeeds with **0 warnings, 0 errors**.
2. `dotnet test Examen.slnx --no-build` passes **100%** with deterministic offline tests covering:
   - `LlmProviderErrorClassifier` classifies `LlmConfigurationException`, `AuthenticationFailedException`, `CredentialUnavailableException`, HTTP `401`/`403`/`404` (`ClientResultException`, `RequestFailedException`, `HttpRequestException`), HTTP `400` with auth/tenant/config markers (including wrapped inside `InnerException`/`AggregateException` and inside raw response content), as `AgentStopReason.ConfigurationError`. (Decision 2)
   - `LlmProviderErrorClassifier` does **not** classify HTTP `429`, `500`/`502`/`503`, generic `400`, or `400` with `context_length_exceeded`/`content_filter` as `ConfigurationError` (they remain `AgentStopReason.Failed`), and `NativeReviewAgent` malformed JSON remains `Failed`. (Decision 2)
   - `NativeLlmCodingAgent` and `NativeReviewAgent` return `AgentStopReason.ConfigurationError` when `IChatClient` throws a deterministic auth/config exception. (Decision 2)
   - `WorkflowEngine` in `Implementing` on `AgentStopReason.ConfigurationError`: invokes `ICodingAgent` exactly once, does **not** invoke `IBuildVerifier`, keeps `State == Implementing`, keeps `FailedAttemptCount` and `LastFailureReason` unchanged, persists the `ExecutionTelemetryRecord` (`StopReason = ConfigurationError`), throws `ProviderConfigurationException` naming role/provider/model/sanitized endpoint, and a subsequent run after fixing the agent succeeds cleanly. (Decision 1, 3, 4)
   - `WorkflowEngine` in `Reviewing` on `AgentStopReason.ConfigurationError`: invokes `IReviewAgent` exactly once, keeps `State == Reviewing`, preserves `Evidence`, `FailedAttemptCount`, and `LastFailureReason`, persists the telemetry record, throws `ProviderConfigurationException` with `role='review'`, and a subsequent run resumes directly in `Reviewing` without re-invoking `ICodingAgent` or `IBuildVerifier`. (Decision 3, 4)
   - `WorkItemState` and the allowed transition set are unchanged, and existing ADR-015 tests for `MaxIterationsReached`, `TimedOut`, `Cancelled`, and `Failed` pass unchanged. (Decision 3)
   - Secret redaction & endpoint sanitization: `StageExecutionMetadata`/diagnostic message strips URL userinfo/query parameters and redacts `Bearer` tokens and `api-key` values; configured `ApiKey` never appears in `ProviderConfigurationException.Message` or persisted `ExecutionHistory`. (Decision 1, 4)
   - `ExamenCliApp` returns `CliExitCodes.ConfigurationError` (`4`) with `[CONFIGURATION ERROR]` on `stderr`, and `McpHitlGuard` / `ExamenMcpTools.RunAsync` surfaces `ProviderConfigurationException` as `McpException`. (Decision 4)
3. `ArchitectureBoundaryTests` remain 100% green (`Examen.Core` and `Examen.Orchestrator.Engine` carry zero LLM SDK or HTTP client dependencies; zero `#pragma`/`[SuppressMessage]` added; `.editorconfig` unchanged). (Decision 1)
