# SoftwareFactory Grill Spec & ADR Template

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
- Spec and ADR paths stay strictly inside the target workspace (relative paths).
- After writing both files, call `factory_init` and stop at HITL Checkpoint 1.
