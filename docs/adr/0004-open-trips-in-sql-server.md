# 0004. Open trips live in SQL Server; Redis keeps only the repeat-scan marker
- Status: accepted (supersedes [0003](./0003-redis-open-trips-and-repeat-scan.md))
- Date: 2026-12-07
- Issue: #56

## Context
ADR 0003 kept the open trip in Redis and removed it after the exit save. Redis and SQL Server cannot share a
transaction, so a failed removal left a stale chargeable open trip: a second exit tap could charge again, and the next
entry was refused for 24 h. The scanner could not clear the key.

## Decision
- Entry writes a `Journey` with `JourneyStatus = InProgress`: ticket type, `RapidPassId` or `TicketId`, the scanned
  entry station and `StartAt` (UTC). A one-time entry saves this row with `Fare = Ticket.Fare` and the ticket `InUse`,
  in one save.
- One open trip per RapidPass: filtered unique index `IX_Journeys_RapidPassId_Open` on `RapidPassId` WHERE
  `JourneyStatus = InProgress`. A second entry, including two taps at the same moment, gets 400 "Already inside. Please
  scan at the exit gate." Nothing is charged.
- One journey per one-time ticket: unique filtered `IX_Journeys_TicketId`. A concurrent second entry fails.
- Exit runs in one database transaction. The open row is closed by a conditional update (`WHERE JourneyStatus =
  InProgress`) that sets the exit station, `EndAt` (UTC) and `Complete`. A RapidPass then gets its fare from `GetFare`
  and a conditional wallet debit (`Balance >= fare`); a one-time ticket is set `Used`.
- If the close updates no row, nothing is charged and the scan gets 400 "Already scanned. Please pass through.". If
  the debit updates no row, the transaction rolls back, the trip stays open and the scan gets the insufficient-balance
  400. If there is no open row, the scan gets "No active journey found".
- Redis keeps only the repeat-scan marker `scan:{id}:{entry|exit}` (10 s, both gate types, both ticket types), set only
  after a successful scan. Redis is advisory: a Redis failure logs a warning and never fails, double-charges or blocks a
  scan. Transition fallback (#56) for trips open at deploy: a one-time `InUse` ticket with no journey row is opened
  from the ticket (`UpdatedAt` as `StartAt`) and closed as usual; remove it two days after deploy (max ticket lifetime).
  A RapidPass with no row is materialized and closed from its legacy key `{rapidPassId}` in one transaction, so no other
  request sees the row. A stale key (trip already Complete) is removed and rejected; a key dated over a minute ahead or
  a day old is ignored and left to expire (accepted: master wrote `UtcNow`, so only a garbage key is out of window). If a
  new-style open row wins the insert, the legacy trip is dropped and that row is closed and charged as usual. Remove the
  RapidPass fallback one day after deploy, with its temporary repository methods and tests.
- A missed exit leaves its `InProgress` row, which blocks the pass with no expiry until Q5 / #58 decide `TimeOut` and
  how the block ends.

## Alternatives considered
- Keep the open trip in Redis with `SET NX` and retries. Rejected: still two stores with no shared transaction, so a
  failed removal can still leave a stale trip.

## Consequences
- The database enforces one open trip per pass and one journey per one-time ticket, and debits a trip's fare once.
- Redis is optional for correctness; losing it only loses the 10 s repeat guard.
- Deploy: the migration must be applied with `dotnet ef database update` or an EF bundle (one transaction), never as a
  hand-run SQL script.
- A missed exit blocks its pass indefinitely until #58. Each entry adds one insert; `GetFare` cost is #59.
- Accepted risk: an anonymous entry scan of a copied RapidPass QR opens a trip that blocks the pass until an exit or
  #58 (scanner auth, #23).
