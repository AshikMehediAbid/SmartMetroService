# Online payment and its callbacks

**Issue:** #65

`POST api/payment` (Bearer), then `POST api/payment/sslcommerz/success|fail|cancel` (anonymous; SSLCommerz posts the
browser there, the client never calls them). Shapes and validation: read the controller and its DTOs; do not copy them
here.

What the code does not tell a client:

- `url` in the purchase response is the gateway page to send the browser to. It is `null` for a wallet purchase, which
  is already complete. For an online payment, the message "Payment successful" only means the payment was started.
- An online payment must be 10 to 500,000 BDT; anything else is a 400 with a message that can be shown.
- 502 means the gateway is down or refused; nothing was charged and the passenger can try again.
- The browser returns to the front end that sent the purchase request (its `Origin`, if it is in `Cors:AllowedOrigins`),
  else to `BaseFeUrl`. The page path is the one in `BaseFeUrl`, so every front end must serve that same path.
- Every callback ends in that redirect, with `status` = `success`, `failed`, `cancelled` or `error`. With
  `error` there is no `transactionId`.
- `status` in the redirect is for display only, since anyone can type that URL. Read the real state from
  `GET api/payment/status/{transactionId}`.
- `failed` can also mean the money was taken but the payment is held as high risk. Its stored status is then `Pending`,
  not `Failed`: tell the passenger to contact support, not to pay again.
- `Pending` can last forever if the passenger closes the browser before the redirect.

Breaking changes for existing clients: none. The redirect parameters are the same as with AamarPay.

Decisions: `docs/adr/` 0005
