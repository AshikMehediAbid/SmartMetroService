# 0005. New online payments go through SSLCommerz; AamarPay stays only for its own callbacks
- Status: accepted
- Date: 2026-12-24
- Issue: #65

## Context
AamarPay stopped working, so passengers could not pay online. SSLCommerz offers the same hosted-page flow, but its
callbacks and validation use different fields (`tran_id` and `val_id` instead of `mer_txnid`).

## Decision
- `PaymentService` starts every online payment with `ISSLCommerzService`. `Payment.PaymentProcessor` is `SSLCommerz`.
- SSLCommerz has its own callback routes, `api/payment/sslcommerz/success|fail|cancel`. The AamarPay service and routes
  stay, so a payment already started there can finish and switching back is a one-line change.
- A payment becomes `Paid` only when the validation API returns `VALID` or `VALIDATED` (validated before) and its
  `tran_id`, amount and `currency_type` equal the stored payment. The `val_id` comes from the browser, so it may belong
  to another, cheaper payment.
- A valid payment whose `risk_level` is not 0, or is missing, is held: it stays `Pending`, a warning is logged, no ticket
  or credit is given, and the browser is redirected with `status=failed`.
- Only the gateway that started a payment may finish it. Each success route refuses the other gateway's payments, so
  the AamarPay route cannot be used to skip the checks above.
- The callback returns the browser to the front end that started the payment: the purchase request's `Origin` travels in
  the callback URL's `origin` query. It is used only when it is in `Cors:AllowedOrigins`; otherwise `BaseFeUrl` is used.
  The page path is always the one in `BaseFeUrl`.
- `SSLCommerz:CallbackUrls` holds paths. The callback URL is that path on the address the client called the API on
  (scheme from `X-Forwarded-Proto` when a proxy on the same machine sends it), so localhost, a tunnel and the deployed
  API need no different settings. A full URL in the setting still wins.
- `tran_id` is 30 random hex characters, because SSLCommerz limits it to 30 and a GUID is longer.
- An online payment must be 10 to 500,000 BDT, SSLCommerz's limits.

## Alternatives considered
- A strategy or factory that picks a gateway at runtime. Rejected: only one gateway is used at a time.
- SSLCommerz's server-to-server notification (IPN) now. Postponed until #32: it arrives at about the same time as the
  browser callback, and two concurrent callbacks can still credit a wallet twice (G10).

## Consequences
- Nothing in the app can release a held payment. Staff find it by the logged warning and refund it in the SSLCommerz
  merchant panel.
- A passenger who pays and closes the browser before the redirect stays `Pending`, as with AamarPay, until IPN is added.
- The new fail and cancel routes set the status without asking the gateway, like the AamarPay ones (G4, #41).
- Deploy: the `SSLCommerz:*` keys must be set first; without them online payment fails, and wallet purchase still works.
