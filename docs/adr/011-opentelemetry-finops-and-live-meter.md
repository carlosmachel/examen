# ADR-011: OpenTelemetry Observability, FinOps Attempt Ledger & Live Iteration Meter

- **Status:** Accepted
- **Date:** 2026-12-08
- **Related:** ADR-001 (Separation by Axis of Change), ADR-004 (`Factory.Cli` Composition Root), ADR-008 (Multi-Provider Registry & Role Routing), ADR-009 (Adversarial Semantic Review)

## Context

Prior to ADR-011, autonomous SoftwareFactory runs suffered from three observability and cost-governance blind spots:

1. **Ephemeral Token Telemetry:** `NativeGrillAgent`, `NativeLlmCodingAgent`, and `NativeReviewAgent` returned `AgentTokenUsage` in memory, but `WorkflowEngine` and `GrillCommandHandler` discarded those counts immediately after each step. Persisted work item JSON snapshots contained no record of token consumption, stage duration, or provider/model usage.
2. **Opaque Latency & Failure Bottlenecks:** When a multi-attempt autonomous run (`Implementing` -> `Verifying` -> `Reviewing`) slowed down or escalated to a human, there were no correlated distributed traces (`Activity`) or quantitative metrics (`Meter`) across LLM turns, deterministic build/test verification, and semantic review.
3. **Brittle FinOps Cost Attribution:** Hardcoding vendor token price tables inside the codebase goes stale rapidly and breaks for custom/local models (`openai-compatible`, enterprise Azure negotiated rates). Yet operators still need immutable point-in-time USD estimates recorded at execution time so historical cost ledgers remain accurate even when rates change later.

## Decision

### 1. 1A — BCL-Native OpenTelemetry Instrumentation in Libraries + Optional OTLP Exporter in `Factory.Cli`

- **Zero External Telemetry Dependencies in Libraries:** All four internal library/engine projects (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) use **strictly** .NET BCL `System.Diagnostics.ActivitySource` and `System.Diagnostics.Metrics.Meter` — zero `OpenTelemetry.*` NuGet packages. This boundary is permanently enforced by `ArchitectureBoundaryTests`.
- **Canonical Telemetry Contract in `Factory.Core`:** `FactoryTelemetry` defines:
  - `ActivitySource("SoftwareFactory", "1.0.0")` and `Meter("SoftwareFactory", "1.0.0")`.
  - Low-cardinality metric instruments: `factory.stage.executions`, `factory.stage.duration_ms`, `gen_ai.client.token.usage.input`, `gen_ai.client.token.usage.output`, and `factory.finops.estimated_cost_usd`.
  - GenAI + Factory semantic tag constants (`factory.work_item.id`, `factory.stage`, `factory.attempt`, `factory.role`, `factory.succeeded`, `factory.stop_reason`, `gen_ai.system`, `gen_ai.request.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `factory.verification.passed`, `factory.review.approved`).
- **Strict Telemetry Hygiene:** Spans and metrics record only structured, low-cardinality operational metadata (work item ID, stage, attempt, provider, model, stop reason, token counts, duration). API keys, credentials, raw prompts, LLM responses, and source code are **never** attached to `Activity` tags or metric dimensions.
- **Opt-In OTLP Export in Composition Root (`Factory.Cli`):** `OpenTelemetry` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` are referenced solely in `Factory.Cli`. `FactoryTelemetryHost.StartIfConfigured` activates `TracerProvider` and `MeterProvider` with OTLP export **only** when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured (with `OTEL_SERVICE_NAME` defaulting to `SoftwareFactory`), ready for `.NET Aspire Dashboard` or any OTLP collector, and adds zero runtime overhead when unset.

### 2. 2B — Immutable FinOps Execution Ledger in `WorkItemContext`

- **Backward-Compatible Snapshot Persistence:** `WorkItemSnapshot` gains an optional trailing `IReadOnlyList<ExecutionTelemetryRecord>? ExecutionHistory = null` property, preserving 100% compatibility with existing JSON state files.
- **Immutable Stage Facts + Point-in-Time Cost:** `WorkItemContext.RecordExecutionTelemetry(ExecutionTelemetryRecord)` appends immutable per-stage records (`Stage` in `{Grill, Implementing, Verifying, Reviewing}`, `AttemptNumber`, `StartedAtUtc`, `DurationMs`, `Succeeded`, `StopReason?`, `Provider?`, `Model?`, `IterationsUsed?`, `TokenUsage?`, `EstimatedCostUsd?`, `Summary?`) and exposes computed FinOps aggregates (`TotalTokenUsage`, `TotalEstimatedCostUsd`, `TotalDurationMs`).
- **User-Configured Pricing (ADR-008 Precedence):** `LlmPricingResolver` resolves optional per-1M token rates (`LlmPricingRate`) from environment variables without hardcoded vendor tables:
  1. Role-specific pair first: `FACTORY_<ROLE>_LLM_INPUT_COST_PER_1M` / `FACTORY_<ROLE>_LLM_OUTPUT_COST_PER_1M` (`GRILL`, `CODING`, `REVIEW`).
  2. Generic fallback pair: `FACTORY_LLM_INPUT_COST_PER_1M` / `FACTORY_LLM_OUTPUT_COST_PER_1M`.
  - When neither variable in the resolved scope is set, pricing is `null` and `EstimatedCostUsd` remains `null`. Explicit zero rates (`0`) are valid (e.g., local models), while malformed or negative values fail fast with `LlmConfigurationException`.
  - `StageExecutionMetadata` passes resolved `(Provider, Model, PricingRate)` optionally into `WorkflowEngine` (via `WorkflowTelemetryMetadata`) and `GrillCommandHandler`, keeping the `WorkflowEngine` (`Factory.Orchestrator.Engine`) decoupled from `Factory.Agents.Providers` (escopo esclarecido pela ADR-012).

### 3. 3A — FreeHand-Inspired Live `meter` & Deterministic BCL Testing

- **Live Iteration Meter:** `AgentInvocationTrackingChatClient` tracks elapsed wall-clock time via `Stopwatch` and enriches live `IProgress<string>` status updates into a compact meter:
  - Before tokens arrive: `Thinking (attempt 1/3, turn 1/12 | 0.0s)...`
  - Once tokens accumulate: `Thinking (attempt 1/3, turn 2/12 | 18.4k tok | 4.2s)...`
  - Each LLM call is wrapped in a `factory.llm.turn` child `Activity` tagged only with turn index and per-turn token counts.
- **Deterministic Offline Verification:** `ObservabilityAndFinOpsTests` exercises spans, trace correlation, metric emission, and zero-secret-leakage guarantees deterministically in xUnit via BCL `ActivityListener` and `MeterListener` without network calls or live collectors.
- **CLI FinOps Rendering:** `CliConsoleRenderer` renders a concise FinOps/Telemetry summary (total duration, tokens, estimated USD cost when configured, and per-stage breakdown) in `run` and `status` outputs across both plain-text and Spectre.Console ANSI modes with full `Markup.Escape` safety.

## Consequences

- **No Built-In Vendor Price Database:** Requiring explicit env vars for USD pricing means cost starts as `null` until configured, but guarantees zero stale pricing surprises and works seamlessly with negotiated Azure contracts and local models.
- **Per-Stage Granularity in State Files:** Storing one `ExecutionTelemetryRecord` per stage execution (rather than per tool call) keeps WorkItem JSON snapshots compact while OTLP spans capture fine-grained `factory.llm.turn` latency when needed.
- **Future Evolution:** Budget guardrails (e.g., `--max-budget-usd` auto-escalation before starting the next autonomous attempt) and token-cache pricing fields (`CachedInputTokens`) can build directly on `ExecutionHistory` and `LlmPricingRate` without breaking snapshot compatibility.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
