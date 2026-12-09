# Journey history

**Issue:** #57

`GET api/journeys` (paged list, optional filters) and `GET api/journeys/{id}` (one journey), both `[Authorize]`. Shapes
and validation: read the controller and its DTOs; do not copy them here.

What the code does not tell a client:

- `fare` is the stored value. A `SingleJourney` fare is the ticket's price, paid at purchase. A `RapidPass` journey has
  `fare` 0 while `status` is `InProgress`; its fare is final only at `Complete`, when it is charged from the wallet at
  exit. Do not show 0 as free.
- While `InProgress`, `toStationName` is the entry station (the row is written with from = to). The exit station is set
  at exit. Do not show the entry station as the destination.
- An `InProgress` journey can stay open indefinitely if the passenger never tapped out (Q5, #58). `TimeOut` is in the
  enum, but nothing sets it yet.
- `endAt` is null while `InProgress`.
- Times are UTC with `Z`; convert them for display. `from` and `to` are exact instants: the client converts the
  passenger's local day into UTC bounds. A value with no offset is read as UTC.
- `id` in the detail route is the journey's integer id, not the ticket or RapidPass Guid.
- Range errors (`page`, `pageSize`, `from` later than `to`) return 400 in the `ApiResponse` envelope. An unparseable
  value (e.g. `ticketType=Foo`, `from=notadate`) gets the framework's automatic 400 with a ProblemDetails body instead.
  Key off the status code, not the body.

Breaking changes for existing clients: none (new routes).

Decisions: `docs/adr/` 0004
