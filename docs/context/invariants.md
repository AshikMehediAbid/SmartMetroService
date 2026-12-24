# Invariants

Rules the domain must keep. Each names what enforces it **today** and its status: ✅ enforced (code + test),
🟡 code only (no test), 🔴 not enforced (a known gap, `known-gaps.md`). A change that touches an invariant keeps it
and, where it is 🟡 or 🔴, adds the test or fix only when that is the issue being worked on.

## Money and fares
| # | Invariant | Enforcement | Status |
| --- | --- | --- | --- |
| M1 | A journey's fare is computed on the server from station order, station distances and `Settings`; a client-supplied amount is never used for a journey. | `PaymentService.CompletePaymentAsync` overwrites `Amount` for `SingleJourney`; `ScannerService` computes RapidPass fares; a single-journey exit takes `Ticket.Fare` | 🟡 |
| M2 | A wallet recharge amount is greater than zero. | `PaymentService.CompletePaymentAsync`, `WalletService.IncreaseWalletBalanceAsync` | 🟡 |
| M3 | Money is exact: `decimal` in code, `decimal(18,2)` in SQL Server, BDT. | `Payment.Amount` only; fares are `int`, wallet balance is `double` | 🔴 G6 |
| M4 | A wallet balance never goes negative. | RapidPass exit: conditional debit (`WHERE Balance >= fare`) ✅; wallet purchase: balance check then debit, not conditional | 🔴 G10 |
| M5 | A wallet debit is saved together with the ticket or journey it pays for; a credit together with the `Paid` payment it comes from. | RapidPass exit: the journey close and the debit are one transaction ✅; online recharge: the credit and `Paid` are one transaction (`PaymentService.MarkPaidAsync`) ✅; wallet purchase: separate saves | 🔴 G10 |
| M6 | Each user has at most one wallet and at most one RapidPass. | code paths create one if missing; no unique index on `UserWallets.UserId` or `RapidPasses.UserId` | 🔴 G10 |
| M7 | A fare is whole taka: `ceil(max(UnitFare × distance, MinimumFare) / 10) × 10`, computed in `decimal` (ADR 0002). | `FareCalculator` (pure) used by `StationService.GetFare`; unit tests and chart/purchase integration tests | ✅ |

## Payments
| # | Invariant | Enforcement | Status |
| --- | --- | --- | --- |
| P1 | A payment is `Paid` only after the gateway's validation confirms it with an amount equal to the stored `Payment.Amount` (SSLCommerz: also the same transaction id and currency, and not high risk). | `PaymentService.FinalizeSslCommerzPaymentAsync`, `PaymentService.FinalizePaymentAsync`; `SSLCommerzPaymentTests` (rejected replies are tested for SSLCommerz only) | ✅ |
| P2 | Finalizing is idempotent per `MerTxnId`: no second ticket or credit. | early return when already `Paid`; unique index on `MerTxnId`; but two concurrent callbacks can both pass the check | 🔴 G10 |
| P3 | A `Paid` payment never changes status. | `UpdatePaymentStatusAsync` skips `Paid`; tested for callbacks one after another (`SSLCommerzPaymentTests`), but a concurrent fail callback can still overwrite it (#32) | 🟡 |
| P4 | Gateway credentials never appear in logs, responses or exception messages. | review; `SSLCommerzPaymentTests` checks the logs for the SSLCommerz password, which its validation API takes in the query string (`HttpClient` logging redacts it) | 🟡 |
| P5 | Only the gateway that started a payment may finish it. | processor checks in `FinalizeSslCommerzPaymentAsync` and `FinalizePaymentAsync` + tests | ✅ |
| P6 | A purchase with an unknown `PaymentFor` is rejected, so it cannot skip the server-side fare (M1). | `PaymentService.CompletePaymentAsync` + test | ✅ |

## Tickets, RapidPass, scanning
| # | Invariant | Enforcement | Status |
| --- | --- | --- | --- |
| T1 | A single-journey ticket is accepted at most once for entry and once for exit; `Used` and `Expired` are terminal; its one journey is written `InProgress` at entry and closed at exit in the same transaction as the conditional `Used` update. | unique filtered index `IX_Journeys_TicketId` (T7); conditional `Used` and close in one transaction; repeat-scan rule (10 s, ADR 0004); scanner integration tests incl. concurrent entries | ✅ |
| T2 | Entry and exit are accepted only at stations between the ticket's from and to station. | `ScannerService` station-order checks | 🟡 |
| T3 | A RapidPass exit is charged only for its open (`InProgress`) journey, once, and charges the fare between entry and exit stations. | conditional close (`WHERE JourneyStatus = InProgress`) and conditional debit in one transaction; `GetFare`; concurrency tests (ADR 0004). A missed exit is not handled (Q5, #58) | ✅ |
| T4 | A QR payload carries only id, expiry and type, encrypted; a forged or altered QR is rejected. | AES encryption; no integrity check (MAC), fixed IV | 🔴 G12 |
| T5 | Ticket expiry is compared in one time base. | creation uses local time, the list endpoint compares with UTC | 🔴 G8 |
| T6 | Each journey has exactly one of `RapidPassId` / `TicketId`, matching its `TicketType`. | `CK_Journeys_TicketType_Id` CHECK constraint + tests | ✅ |
| T7 | A one-time ticket has at most one journey; a RapidPass journey has no `TicketId`, so RapidPass journeys may repeat. | unique filtered index `IX_Journeys_TicketId` (`WHERE TicketId IS NOT NULL`) + tests | ✅ |
| T8 | A RapidPass has at most one open (`InProgress`) journey. | unique filtered index `IX_Journeys_RapidPassId_Open` (`RapidPassId` WHERE `JourneyStatus = InProgress`) + concurrent-entry tests | ✅ |
| T9 | A single-journey ticket exits only within 100 minutes of its entry scan (the journey's `StartAt`); its `ExpiryTime` is checked at entry only. A later exit is rejected and changes nothing. | `ScannerService.HandleInUseTicket` (`MaxTripDuration`); scanner integration tests | ✅ |

## Identity and ownership
| # | Invariant | Enforcement | Status |
| --- | --- | --- | --- |
| I1 | The caller is taken from the token, never from request data. | controllers read `User`; `PaymentController` checks body e-mail = token e-mail | 🟡 |
| I2 | A user reaches only their own tickets, payments, wallet, RapidPass and journeys; another user's → 404. | wallet, ticket list, RapidPass: scoped by token ✅ in code; journey history: scoped by token ✅ (`JourneyHistoryTests`); ticket PDF and payment status: not scoped | 🔴 G5 |
| I3 | Station and settings changes require the `Admin` role. | settings ✅ (`AdminController`); station create/update/delete anonymous | 🔴 G4 |
| I4 | Passwords are stored only as BCrypt hashes; refresh tokens only as SHA-256 hashes. | `AccountService`, `ProfileService` | 🟡 |
| I5 | E-mail and phone number identify at most one user. | checked in `RegisterNewUserAsync`; no unique index | 🔴 G10 |

## Tests
| # | Invariant | Enforcement | Status |
| --- | --- | --- | --- |
| X1 | Tests never run against a database they did not create. | `scripts/ci.sh` guard (`SMARTMETRO_TEST_DB`, name contains `test`) | 🟡 G3 |
