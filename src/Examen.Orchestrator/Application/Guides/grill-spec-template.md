# Examen Grill Spec & Optional ADR Template

Every work item must have a Spec. An ADR is optional and should be included only when durable architectural decisions need recording.

## Spec Template (`docs/specs/<work-item-id>.md`)
```markdown
# <WorkItemId>: <Title>

## Problem & Goal
- What user or engineering problem is being solved and why now?

## Scope
### In Scope
- Concrete deliverables and public contracts

### Out of Scope
- Explicit non-goals to prevent scope creep

## Functional Requirements
1. Requirement 1 (testable, unambiguous)
2. Requirement 2

## Edge Cases & Error Handling
- Invalid inputs, boundary conditions, failure modes

## Verification & Acceptance Criteria
- Exact deterministic build/test commands expected to pass
- Specific unit/integration tests that must be added
```

## ADR Template (`docs/adr/<work-item-id>.md`)
```markdown
# ADR-<NNN>: <Title>

- **Status:** Proposed
- **Date:** YYYY-MM-DD

## Context
Why this architectural choice is required and what constraints apply.

## Decision
Key structural decisions, boundaries, and contracts.

## Consequences
- Positive outcomes
- Trade-offs and future evolution notes
```

## Grill Readiness Criteria
- Repository files and existing standards were inspected before drafting.
- All ambiguous requirements were resolved with short, single-question turns.
- The Spec path stays strictly inside the target workspace (relative path); when an ADR is included, its path does too.
- Keep generated ADRs durable: document architectural decisions, contracts, boundaries, and trade-offs, not brittle source line numbers or private implementation details.
- For a new work item, after writing the Spec and optional ADR, call MCP `examen_init` or CLI `examen init` and stop at HITL Checkpoint 1.
- For an item already in `AwaitingSpecApproval`, including after `reopen-spec`, revise its workspace Spec and optional ADR directly and re-present them for approval; do not register it again.
- Ask for human confirmation before any human-decision action, including CLI `reopen-spec` and MCP `examen_reopen_spec`.
