# ADR-0NN: <English title>

- **Status:** Proposed
- **Date:** YYYY-MM-DD
- **Related:** ADR-0XX (<short label>), ... | None

<!-- Status is one of: Proposed, Accepted, Superseded. Use `None` in Related when no other ADR applies. No other header bullets. -->

## Context

<!-- The problem and the forces at play: what is true today, what hurts, and why a decision is needed now. -->

## Decision

<!-- What we decide, stated as rules ("must", "only", "never") and concrete names, paths, numbers and identifiers. -->

## Consequences

<!-- Positive outcomes and trade-offs accepted by this decision, including what is deferred to future ADRs. -->

## Verification Criteria

<!-- Every "must/only/never" in Decision must appear here as a verifiable criterion: a test or a deterministic check (build, analyzer, script). -->

1. `dotnet build SoftwareFactory.slnx` with **0 warnings, 0 errors**.
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green, with tests covering:
   - <criterion mapped to a "must/only/never" in Decision>
