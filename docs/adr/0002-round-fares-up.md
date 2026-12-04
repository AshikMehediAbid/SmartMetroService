# 0002. Round fares up to the next 10 taka
- Status: accepted
- Date: 2026-12-04
- Issue: #35

## Context
A journey's fare is `max(UnitFare × distance, MinimumFare)`. The code then rounded it to the nearest 10 with
`Math.Round`, which uses banker's rounding (25 → 20, 35 → 40), while the variable was named `roundupTo10`. Open
question Q3 asked whether fares should round up, to the nearest 10, or half up. A decision of 2026-10-31 chose
nearest 10 with halves up; it was never recorded as an ADR and never implemented.

No nearest-10 rule reproduces the official Dhaka MRT fare chart (https://dhakametrorail.org/files/fare-chart.svg) at
5 Tk/km. Rounding up reproduces it with the seeded station distances (#51). Some English numerals on the chart disagree
with its Bengali numerals; the Bengali ones are used. Mirpur 11 ↔ Shahbag is read as 60 in both directions, because
the chart prints 50 one way, which is a typo.

## Decision
Fares are whole taka, rounded up to the next 10 after the minimum is applied, computed in `decimal`:

    fare = ceil(max(UnitFare × distance, MinimumFare) / 10) × 10

Examples: 20 → 20, 20.1 → 30, 24 → 30, 25 → 30, 30 → 30, 30.1 → 40.

The rule is implemented in one pure function, `FareCalculator` in `SmartMetroService.Application`, which
`StationService.GetFare` uses. Unit tests cover the boundaries, and integration tests check every seeded station pair
against the official chart and a wallet purchase. Decimal arithmetic is required: a distance summed as `double` can come out as e.g. 6.000000000000001 km, which at
5 Tk/km would round up a whole step to 40; converting the distance to decimal (about 15 significant digits) drops that noise.

This replaces the 2026-10-31 nearest-10 decision, which was never recorded.

## Consequences
- Some fares rise by 10 taka. Existing tickets, journeys and pending payments keep their stored amounts. There is no
  migration.
- The API shape does not change; `StationFareDto` and the routes are the same. No contract in `docs/contracts/` changes.
- Fares stay `int` (whole taka). Moving the wallet balance to `decimal` is still open (G6, #34).
- The station distances in the seed data are fitted to the chart under this rule, not surveyed track lengths.
- Kamlapur is not in the seeded data and is not priced.
