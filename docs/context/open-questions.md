# Open questions

Product decisions the code does not answer. Ask the product owner; record the answer here (and in an ADR when it was
contested), then close the row. Quote a question by its id (`Q3`) in issues, grilling sessions and reviews.
Priority: P1 blocks safe operation or the next feature, P2 blocks a later feature, P3 can wait.

| # | Pri | Question | Why it matters | Today |
| --- | --- | --- | --- | --- |
| Q1 | P1 | **How does a gate scanner authenticate?** A device credential (API key, client-credentials token from Keycloak), a station-staff login, or network isolation? | `POST api/scanner/qr-data` moves tickets and charges wallets; it is anonymous today (gap G4). | Anonymous. |
| Q2 | P2 | **Which identity provider is the long-term one?** Keep both our own JWT and Keycloak, or move fully to Keycloak? | Two token issuers, two user-creation paths, and roles from two places; every auth change has to handle both. | Both, chosen per token by issuer. |
| Q5 | P2 | **What if a RapidPass entry is never closed?** The open journey stays `InProgress` with no expiry; with no exit there is no charge and no record. Should it charge a maximum fare, record a `TimeOut` journey, or block the next entry? | Free rides, and `JourneyStatus.TimeOut` is unused. A missed exit blocks the pass with no expiry. | The open journey (`InProgress`) blocks the pass with no expiry; no charge or record of a timeout. #58 decides `TimeOut` and how the block ends (ADR 0004). |
| Q6 | P1 | **Should login issue a refresh token before the e-mail is verified?** `AuthFlowTests` expects one; the code issues none for an unverified user. | Decides gap G2: whether the test or the code is wrong. | No refresh token until verified. |
| Q7 | P2 | **What does buying a RapidPass online buy?** `PaymentFor.RapidPass` finalizes by creating a `Ticket` row of type `RapidPass` with the paid amount as its fare, but the RapidPass itself is a separate entity charged per journey from the wallet. | The payment may create a ticket nothing uses. | Creates a `RapidPass`-type ticket row. |
| Q8 | P3 | **Refunds and cancellations.** Can a passenger cancel an unused ticket or recover a failed wallet debit? | No refund path exists for wallet or AamarPay payments. | None. |
| Q9 | P3 | **One line or several?** Fares and route checks assume one straight line ordered by `StationOrder`. | A second line or a branch breaks fare calculation and route checks. | One line. |
| Q10 | P2 | **Should the scanner check a RapidPass QR's expiry?** The QR expires after a day and can be refreshed, but the scanner checks only the balance and the open journey. | An old screenshot of a RapidPass QR keeps working. | Not checked. |

## Closed

- **Q4 — An expired ticket inside the gates.** Closed 2026-12-10. A single-journey ticket's `ExpiryTime` is checked at
  the entry gate only. After the entry scan the passenger must exit within 100 minutes of it; a later exit is rejected
  and the passenger is sent to the station office. The ticket stays `InUse` and its journey `InProgress`: how the
  station office closes them (status, fare, endpoint) is not decided and has no endpoint yet. RapidPass trips are not
  covered; their timeout is Q5 / #58.

- **Q3 — Fare rounding and unit.** Closed 2026-12-04 (#35), [ADR 0002](../adr/0002-round-fares-up.md). Fares are whole
  taka, rounded up to the next 10 after the minimum: `ceil(max(UnitFare × distance, MinimumFare) / 10) × 10`. This
  replaces the earlier nearest-10 decision of 2026-10-31, which was never implemented.
