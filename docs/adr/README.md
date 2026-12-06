# Architecture Decision Records

A decision that was contested, or that a later reader would otherwise undo, gets an ADR in the same PR as the code:
copy [`0000-template.md`](./0000-template.md) to `NNNN-<slug>.md` (next number, four digits), 20–40 lines, and add a
row below. A reversed decision is marked `superseded by NNNN`, never deleted.

Decisions made before the harness existed (layered projects, EF Core code-first on SQL Server, two token issuers,
Redis for RapidPass entries, AamarPay) are described in [`../context/architecture.md`](../context/architecture.md).
Write an ADR for one of them when it is changed or challenged.

| ADR | Decision |
| --- | --- |
| [0002](./0002-round-fares-up.md) | Fares are whole taka, rounded up to the next 10 after the minimum (replaces the unrecorded nearest-10 decision of 2026-10-31). |
| [0003](./0003-redis-open-trips-and-repeat-scan.md) | Redis holds the open trip for both ticket types until exit; a journey is written at exit; a second RapidPass entry is rejected until exit; a repeat scan within 10 s is rejected (400). |

Number 0001 is reserved for the scanner authentication decision (issue #23), which is still in progress, so the numbering skips it.
