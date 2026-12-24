# State machines

Statuses and the transitions the code performs today. A change that adds a status or a transition updates this file
in the same PR. Statuses are stored as `int` (enums) or `nvarchar` (payment); the only database CHECK constraint is
`CK_Journeys_TicketType_Id` on `Journeys`.

## Single-journey ticket (`TicketStatus`)

```text
            entry scan, station inside route       exit scan, station inside route
  Fresh ───────────────────────────────────> InUse ───────────────────────────────> Used
    │                                          │
    │ ExpiryTime passed                        │ exit more than 100 min after entry
    ▼                                          ▼
  Expired                                   (exit rejected; stays InUse — see note)
```

| From | Event | To | Where |
| --- | --- | --- | --- |
| — | purchase completes (wallet or verified online payment) | `Fresh`, `ExpiryTime = now + 2 days` | `TicketService.GenerateQrTicketAsync` |
| `Fresh` | entry-gate scan at a station between the ticket's from and to; one save writes the `InProgress` journey (entry station, `StartAt` UTC, fare = `Ticket.Fare`) and sets the ticket `InUse` | `InUse` | `ScannerService.HandleFreshTicket` |
| `InUse` | exit-gate scan at a station between from and to, within 100 minutes of the journey's `StartAt`; one transaction closes the open journey (conditional on `InProgress`; exit station, `EndAt` UTC, `Complete`) and sets the ticket `Used` (conditional) | `Used` | `ScannerService.HandleInUseTicket` |
| `Fresh` | listing the user's tickets after `ExpiryTime` | `Expired` | `TicketRepository.MarkOldFreshTicketsAsExpiredAsync` |
| `InUse` | exit-gate scan more than 100 minutes after the journey's `StartAt` | rejected, "please contact the station office"; ticket stays `InUse`, journey stays `InProgress` | `ScannerService.HandleInUseTicket` |
| `Used`, `Expired` | any scan | rejected | `ScannerService.HandleSingleJourneyTicket` |

Rules: `Used` and `Expired` are terminal. A `Fresh` ticket scanned at an exit gate, or an `InUse` ticket at an entry
gate, is rejected without a change. A repeat scan of the same ticket at the same gate type within 10 seconds of a
successful scan is rejected with "Already scanned. Please pass through." and nothing is saved (ADR 0004).

A one-time ticket has at most one journey (unique `IX_Journeys_TicketId`), so a concurrent second entry fails. An exit
with no `InProgress` journey is rejected with "No active journey found", except for the transition fallback below.

Transition fallback (ADR 0004, #56 follow-up): an `InUse` ticket with no journey row at all was opened before the deploy;
its exit writes the `InProgress` row first (`StartAt` = `UpdatedAt` in UTC, `Fare = Ticket.Fare`), then closes it as above. The 100-minute
limit is checked against that `StartAt` before the row is written, so a rejected overstay writes nothing.

Note: `ExpiryTime` is checked at the entry gate only. When an entry scan finds a `Fresh` ticket past `ExpiryTime`, the
code sets `ExpiryTime = now` and rejects the scan but leaves the status `Fresh`. Once inside, the ticket's expiry no
longer matters: the passenger must exit within 100 minutes of the entry scan (the journey's `StartAt`), so a ticket that
expires during the trip still exits. An exit past the limit is rejected and the passenger goes to the station office;
the ticket stays `InUse` and its journey `InProgress`, and no endpoint resolves them yet (Q4, closed 2026-12-10).

`InUse` (4) has a higher number than `Expired` (3); do not compare statuses numerically.

## Journey (`JourneyStatus`, both ticket types)

A journey is one row, written at entry as `InProgress` and closed at exit as `Complete`. `TicketType` is `SingleJourney`
(1) or `RapidPass` (2); exactly one of `RapidPassId` / `TicketId` is set, matching it (`CK_Journeys_TicketType_Id`, see
`data-model.md`). An open journey has `EndAt` null. A RapidPass's `Fare` is set at exit.

| From | Event | To | Where |
| --- | --- | --- | --- |
| — | RapidPass entry scan, no open journey for the pass; row written with entry station and `StartAt` (UTC) | `InProgress` | `ScannerService` (entry) |
| — | one-time entry scan; row written with `TicketId` and `Fare = Ticket.Fare`, in the same save as the ticket's `InUse` | `InProgress` | `ScannerService.HandleFreshTicket` |
| `InProgress` | RapidPass exit scan: conditional close (exit station, `EndAt` UTC, fare from `GetFare`) and conditional wallet debit (`Balance >= fare`), one transaction | `Complete` | `ScannerService` (exit) |
| `InProgress` | one-time exit scan: conditional close, in the same transaction as the ticket's conditional `Used` | `Complete` | `ScannerService.HandleInUseTicket` |

Rules:
- A RapidPass entry while its open journey exists is rejected with "Already inside. Please scan at the exit gate." Two
  concurrent entries: the unique index `IX_Journeys_RapidPassId_Open` (`RapidPassId` WHERE `JourneyStatus = InProgress`)
  lets one through; the other is rejected the same way. Nothing is written or charged.
- An exit whose conditional close updates no row (already closed) charges nothing and is rejected with "Already scanned.
  Please pass through.". An exit whose wallet debit updates no row (`Balance < fare`) rolls the whole transaction back:
  the trip stays `InProgress` and the response is the insufficient-balance 400.
- An exit with no `InProgress` journey is rejected with "No active journey found", unless a legacy Redis key `{rapidPassId}`
  with `Gate = Entry` exists (transition fallback, ADR 0004). Then the row, its close and its debit commit in one
  transaction, so no other request ever sees an `InProgress` row. A key whose trip is already `Complete` is removed and
  rejected; a key dated more than a minute ahead or more than a day old is ignored. Any successful exit removes the key.
- A scan whose station id does not exist is rejected with 400 "Invalid station" before any write; no repeat
  marker is set.
- A repeat scan of the same id at the same gate type within 10 seconds of a successful scan is rejected with "Already
  scanned. Please pass through." (ADR 0004). This marker is in Redis; its loss is not a failure (see `architecture.md`).

`TimeOut` exists in the enum but nothing writes it. A missed exit leaves its `InProgress` row, which blocks that pass
with no expiry and no charge until open question Q5 and issue #58 decide the timeout and how the block ends.

## RapidPass QR

| Event | Effect | Where |
| --- | --- | --- |
| first `GET api/tickets/rapidpass` | RapidPass created, QR with `ExpiryTime = now + 1 day` | `TicketService.GetOrCreateUserRapidPass` |
| `GET` after expiry | QR regenerated, new 1-day expiry | same |
| `PUT api/tickets/rapidpass` | QR regenerated, new 1-day expiry | `TicketService.RefreshRapidPass` |

The scanner does not check a RapidPass QR's expiry today (it checks wallet balance and the open journey).

## Payment (`Payment.Status`, strings)

```text
  Pending ──verified success──> Paid   (terminal)
     │
     ├──fail callback──> Failed
     └──cancel callback──> Cancelled
```

| From | Event | To | Where |
| --- | --- | --- | --- |
| — | SSLCommerz returned a `GatewayPageURL` | `Pending` | `SSLCommerzService.SavePendingPaymentAsync` |
| `Pending` (or `Failed`/`Cancelled`) | SSLCommerz success callback + validation `VALID`/`VALIDATED` + transaction id, amount and currency equal + not high risk | `Paid`, `PaidAt`, gateway ids stored; wallet credited or ticket created | `PaymentService.FinalizeSslCommerzPaymentAsync` |
| `Pending` (or `Failed`/`Cancelled`) | SSLCommerz success callback, but validation does not match or is high risk | no change | same |
| `Pending` (or `Failed`/`Cancelled`) | AamarPay success callback + validation `Successful` + amount equal | `Paid`, `PaidAt`, gateway ids stored; wallet credited or ticket created | `PaymentService.FinalizePaymentAsync` |
| `Paid` | success callback again | no change, reports success | same |
| any but `Paid` | fail / cancel callback | `Failed` / `Cancelled` | `PaymentService.UpdatePaymentStatusAsync` |

Rules: only a verified validation reaches `Paid`; `Paid` never changes. Today a `Failed` or `Cancelled` payment can still
become `Paid` if a later success callback validates, and the fail/cancel callbacks are anonymous (known gap G4).

## OTP (`UserOTP`)

| Event | Effect |
| --- | --- |
| generate | new row, `ExpiryDate` = now + 10 min (e-mail verification) or + 30 min (password recovery), `IsUsed = false` |
| verify via `POST api/account/Verify-otp` | valid when a row matches e-mail, code and type, is unused and unexpired (`UserOTPRepository.GetOtpDataAsync`); for e-mail verification the user is marked verified and the row used; a code of another type is only checked, not used up |
| verify via `GET api/account/verifyemail` | same match, through `OTPService.ValidateOtpAsync`; the user is marked verified and the row used in one save. An already verified user succeeds without a code check |

A wrong, used or expired code changes nothing. No attempt limit exists on either path (known gap G13).

## Refresh token (`Token`)

| Event | Effect |
| --- | --- |
| login / rotate | new row, `ExpiredAt = now + 1 month` |
| `POST api/account/token` with a live token | old row `RevokedAt = now`, new token issued |
| reuse of a revoked token | every active token of that user revoked; 401 |
| logout | all of the user's active tokens revoked (by `sub`), or the cookie's token |
