# 0000. Record architecture decisions

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Process
- Implementation: This documentation series and root AGENTS.md; no application port
- Supersedes: None
- Superseded by: None

## Context

The cartographer's architectural choices are spread across source, short commit
messages and external documentation. The modernization needs a durable account
of what exists, why it exists where that is known, and what is selected next.
Halcyon's ADR convention is useful, but its simulator policies do not bind this
separate application.

## Decision

Keep an Anaximander2-owned series under `docs/adr/`, numbered sequentially from
0000 in recording order, with descriptive filenames and an index. Each record
has title, status, date, context, decision, consequences and evidence, plus
implementation state and explicit supersession fields.

Use Accepted, Proposed or Superseded statuses. Acceptance selects a direction;
implementation and verification are reported independently. Retrospectives are
labelled and dated when recorded, with historical commit/author dates separately
identified; an earliest inspected occurrence is not proof of the original decision
date. Do not infer approval or motivation from implementation or a subject line.

Preserve accepted context and reasoning. A changed decision gets a new number
and reciprocal, scoped Supersedes/Superseded-by links; update old status metadata
and the index. Implementation evidence may be appended, clearly dated, without
rewriting the original reasoning. Proposed options may be refined as evidence
develops. Do not mark historical records superseded just because a
replacement is planned but has not yet changed the application.

Read relevant ADRs before architecture changes; update records and index in the
same commit as implementation. Audit completeness as work proceeds and add
later historical findings with their provenance. This instruction also lives in
root AGENTS.md.

## Consequences

The record is useful before the port builds. Unknown rationale and unrun checks
remain visible. Records group consequential choices rather than cataloguing each
class or package. This adds a small documentation obligation to implementation;
unversioned conversation alone would lose the evidence and decision boundaries.

## Evidence

- [Root instructions](../../AGENTS.md), [index](README.md), [template](template.md).
- Maintainer direction recorded 2026-11-13: establish an evidence-backed series,
  distinguish selected direction from implementation, and maintain it with changes.
- Halcyon [process](../../../halcyon/docs/adr/0000-record-architecture-decisions.md)
  and [index](../../../halcyon/docs/adr/README.md), inspected at HEAD `3d7cc5e7`
  with a dirty working tree. We adapt their convention, not their whole policy.
