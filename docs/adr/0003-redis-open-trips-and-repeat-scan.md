# 0003. Redis holds the open trip for both ticket types; repeat scans are rejected
- Status: Superseded by [0004](./0004-open-trips-in-sql-server.md)
- Date: 2026-12-06
- Issue: #56

## Context
Only RapidPass entries were kept in Redis, and a journey row was written only for a RapidPass. A single-journey ticket
kept no entry station or time, so its exit could not record where the passenger got in. Gate scans had no guard
against a repeat scan of the same id a few seconds after a successful one (passback).

## Decision
- Redis (`IDistributedCache`) holds the open trip for both ticket types until exit: the entry station and the entry
  time (UTC), under the RapidPass id or the ticket id, for one day.
- A journey is written only at exit, in one save with the RapidPass wallet debit or with the single-journey ticket's
  change to `Used`.
- A RapidPass entry is rejected with 400 "Already inside. Please scan at the exit gate." while its entry is cached.
  Nothing is written or charged. The cached entry keeps its one-day TTL, so a missed exit blocks the pass for up to a
  day.
- A repeat scan of the same id at the same gate type within 10 seconds of a successful scan is rejected with 400
  "Already scanned. Please pass through." Nothing is saved and the gate does not open. A failed scan sets no marker.
- A single-journey exit with no cached entry (a ticket already `InUse` at deploy, or a lost Redis key) is accepted. The
  journey starts at the ticket's purchased from-station and at `UpdatedAt` in UTC, and a warning is logged.

## Alternatives considered
- (a) An `InProgress` journey row in SQL at entry, with a database-enforced single open trip. Rejected by the user:
  the RapidPass logic stays as it is.
- (b) Return 200 "please pass" on a repeat scan. Rejected: it reopens passback.

## Consequences
- Accepted risk: two scans of the same RapidPass at two different entry gates at the same instant can both pass.
  `IDistributedCache` has no set-if-absent; closing this needs a Redis client with `SET NX`.
- Accepted risk: two simultaneous RapidPass EXIT scans can both pass and charge twice. The wallet has no
  concurrency control (G10, #32). For one-time tickets the unique index on `Journeys.TicketId` fails the second save.
- Accepted risk: until scanner auth (#23), an anonymous entry scan of a copied RapidPass QR can block that pass for
  up to a day. A missed exit does the same until #58 decides the fine and block-until-paid rule (Q5).
- A cache failure after a committed save (the journey and debit) is logged as a warning and the scan still passes.
  A failed open-trip write at a one-time entry happens before the save, so the ticket stays `Fresh`.
- Accepted risk: if removing a RapidPass open trip fails after the exit is saved, the cached entry stays. Another
  exit scan after the 10 s window is then charged again from that entry, and the pass is refused at entry gates until the
  key expires (up to a day). A guard that rejects an exit whose journey is already recorded is a follow-up.
- Accepted risk: two simultaneous entry scans of the same `Fresh` one-time ticket can both pass; `Ticket` has no
  concurrency token. Only one of them can exit (unique index on `Journeys.TicketId`).
- Cache keys: `{rapidPassId}` (RapidPass trip), `ticket-entry:{ticketId}` (one-time trip), `scan:{id}:{entry|exit}` (10 s repeat marker).
- One-time tickets now need Redis at entry. Their exit still works without it, through the fallback.
- `Journeys` gains `TicketType` and an explicit `TicketId`. Existing rows are backfilled to RapidPass (DB default 2),
  and `TicketId` is unique where not null (`IX_Journeys_TicketId`).
