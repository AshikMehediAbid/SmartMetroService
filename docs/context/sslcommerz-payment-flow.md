# SSLCommerz payment flow

This document tells you how the online payment operates. It uses the ASD-STE100 (Simplified Technical English)
guidelines: short sentences, simple verbs, and one name for each item.

## 1. Purpose

A passenger can pay online for these three items:

- A ticket for one journey (`SingleJourney`)
- A wallet recharge (`WalletRecharge`)
- A RapidPass (`RapidPass`)

SSLCommerz collects the money. The API does not receive card data.

The API gives the ticket or the wallet credit only after SSLCommerz confirms the payment. This is the most important
rule in this document.

## 2. Terms

| Term | Meaning |
| --- | --- |
| Passenger | The person who pays. |
| Angular app | The website that the passenger uses. |
| API | The SmartMetroService backend. |
| SSLCommerz | The external payment company. |
| Payment page | The SSLCommerz web page where the passenger pays. |
| Callback | The request that the browser sends to the API after the payment page. |
| Validation | The request that the API sends to SSLCommerz to confirm a payment. |
| Result page | The Angular page that shows the result to the passenger. |
| `tran_id` | The payment number that the API makes. The database column is `MerTxnId`. |
| `val_id` | The validation number that SSLCommerz makes. The database column is `PgTxnId`. |
| Origin | The address of the website that sent the request. Example: `https://smartmetrobd.vercel.app`. |

## 3. The parts of the system

```mermaid
flowchart LR
    App["Angular app"] -->|"POST api/payment"| Controller["PaymentController"]
    Page["SSLCommerz payment page"] -->|"Callback"| Controller
    Controller --> Payment["PaymentService"]
    Payment --> Ssl["SSLCommerzService"]
    Payment --> Station["StationService"]
    Payment --> Ticket["TicketService"]
    Payment --> Wallet["WalletService"]
    Ssl -->|"Start and validation"| SslApi["SSLCommerz API"]
    Payment --> Db[("SQL Server")]
    Ssl --> Db
```

| Part | Function |
| --- | --- |
| [`PaymentController`](../../SmartMetroService.Api/Controllers/PaymentController.cs) | Receives the requests and the callbacks. Sends the browser to the result page. |
| [`PaymentService`](../../SmartMetroService.Application/Managers/PaymentService.cs) | Calculates the amount. Examines the validation result. Gives the ticket or the credit. |
| [`SSLCommerzService`](../../SmartMetroService.Application/Managers/SSLCommerzService.cs) | Sends the requests to SSLCommerz. Saves the new payment. |
| [`AllowedOrigins`](../../SmartMetroService.Api/Configurations/AllowedOrigins.cs) | Reads the list of permitted websites. Selects the result page. |
| [`Payment`](../../SmartMetroService.Domain/Entities/Payment.cs) | Holds the payment data in the database. |

## 4. The full flow

This diagram shows a payment that is successful.

```mermaid
sequenceDiagram
    autonumber
    actor P as Passenger
    participant A as Angular app
    participant S as API
    participant D as SQL Server
    participant G as SSLCommerz

    P->>A: Selects "Pay online"
    A->>S: POST api/payment with the token
    S->>S: Examines the user and calculates the amount
    S->>G: Sends the payment data and the callback URLs
    G-->>S: Sends the URL of the payment page
    S->>D: Saves the payment as Pending
    S-->>A: Sends the URL
    A->>G: Opens the payment page
    P->>G: Pays
    G-->>P: Tells the browser to send the callback
    P->>S: POST sslcommerz/success with tran_id and val_id
    S->>D: Finds the payment
    S->>G: Asks for validation of val_id
    G-->>S: Sends the validation result
    S->>S: Compares the result with the payment
    S->>D: In one transaction: adds the ticket or the credit, and changes the payment to Paid
    S-->>P: Sends the browser to the result page
```

## 5. Stage 1: Start the payment

The Angular app sends `POST api/payment` with the token of the passenger.

```json
{
  "userEmail": "passenger@example.com",
  "paymentMethod": "Online",
  "paymentFor": "WalletRecharge",
  "amount": 500
}
```

For a ticket, the app also sends `fromStationId` and `toStationId`.

The API then does these steps:

1. It compares `userEmail` with the email in the token. If they are different, it stops with status 401.
2. It examines `paymentFor`. If the value is unknown, it stops with status 400.
3. It sets the amount. Refer to the table below.
4. It makes sure that the amount is from 10 to 500,000 BDT. These are the SSLCommerz limits.
5. It makes a random `tran_id` with 30 characters. SSLCommerz does not permit a longer number.
6. It sends the payment data to SSLCommerz.
7. It saves the payment with the status `Pending`.
8. It sends the URL of the payment page to the Angular app.

| `paymentFor` | Source of the amount |
| --- | --- |
| `SingleJourney` | The API calculates the fare. It ignores the amount from the app. |
| `WalletRecharge` | The passenger selects the amount. |
| `RapidPass` | The app sends the amount. |

If SSLCommerz does not accept the request, the API does not save a payment. It sends status 502.

> **Note:** The response message is "Payment successful". This message means only that the payment started.

## 6. Stage 2: The passenger pays

The Angular app opens the payment page. The passenger pays on this page.

SSLCommerz then tells the browser to send a callback to the API:

| Result on the payment page | Callback |
| --- | --- |
| The passenger paid. | `POST api/payment/sslcommerz/success` |
| The payment failed. | `POST api/payment/sslcommerz/fail` |
| The passenger cancelled. | `POST api/payment/sslcommerz/cancel` |

A callback does not contain a token, because it comes from the payment page. Thus, any person can send a false
callback. For this reason, the API does not trust the success callback. It always does the validation.

## 7. Stage 3: Confirm the payment

The API does these checks for each success callback:

```mermaid
flowchart TD
    Start(["Success callback"]) --> HasTran{"Is there a tran_id?"}
    HasTran -->|No| Error["Result: error"]
    HasTran -->|Yes| HasVal{"Is there a val_id?"}
    HasVal -->|No| Failed["Result: failed<br/>The payment does not change"]
    HasVal -->|Yes| Found{"Is this an SSLCommerz<br/>payment in the database?"}
    Found -->|No| Failed
    Found -->|Yes| Paid{"Is it Paid already?"}
    Paid -->|Yes| Success["Result: success"]
    Paid -->|No| Validate["Ask SSLCommerz for validation"]
    Validate -->|No correct answer| Error
    Validate -->|Answer| Match{"Are the status, tran_id,<br/>amount and currency correct?"}
    Match -->|No| Failed
    Match -->|Yes| Risk{"Is the risk level 0?"}
    Risk -->|No| Failed
    Risk -->|Yes| Deliver["Give the ticket or the credit<br/>Set the payment to Paid"]
    Deliver --> Success
```

| Check | Correct value | Reason |
| --- | --- | --- |
| Status | `VALID` or `VALIDATED` | `VALIDATED` means that a validation occurred before. |
| `tran_id` | The same as in the database | A person can send the `val_id` of a different payment. |
| Amount | The same as in the database | A person can pay a smaller amount. |
| Currency | `BDT` | The API sells only in BDT. |
| Risk level | `0` | SSLCommerz can find a payment that is not safe. |

If all the checks are correct, the API gives one of these items:

- **Wallet recharge:** The API adds the amount to the wallet.
- **Ticket or RapidPass:** The API makes a ticket with a QR code.

The API then sets the payment to `Paid`. The API saves the ticket or the credit and the `Paid` status in one transaction.
If a save fails, the API gives nothing, and the payment status does not change. If the browser sends the same callback again, the API does not give a second
ticket or credit.

## 8. Stage 4: Go back to the website

The API sends the browser to the result page. The address has this format:

```text
https://smartmetrobd.vercel.app/payment-result?transactionId=<tran_id>&status=<result>
```

| `status` | Meaning |
| --- | --- |
| `success` | The payment is `Paid`. The passenger has the ticket or the credit. |
| `failed` | The API did not accept the payment, or the payment failed. |
| `cancelled` | The passenger cancelled the payment. |
| `error` | The API could not complete the callback. There is no `transactionId`. |

> **Caution:** Do not use `status` in the address as proof of payment. A person can change the address. Get the correct
> status from `GET api/payment/status/{transactionId}`.

### How the API selects the website

More than one website can use the same API. The API sends the passenger back to the website that started the payment.

```mermaid
flowchart LR
    Request["POST api/payment<br/>with Origin header"] --> Known{"Is the origin in<br/>Cors:AllowedOrigins?"}
    Known -->|Yes| Add["Add the origin<br/>to the callback URL"]
    Known -->|No| Default["Use BaseFeUrl"]
    Add --> Again{"Callback: is the origin<br/>permitted?"}
    Again -->|Yes| Same["Go to the same website"]
    Again -->|No| Default
```

| Payment started from | Passenger goes to |
| --- | --- |
| `http://localhost:4200` | `http://localhost:4200/payment-result` |
| `https://smartmetrobd.vercel.app` | `https://smartmetrobd.vercel.app/payment-result` |
| A website that is not in the list | The address in `BaseFeUrl` |

The API examines the origin two times. This prevents a redirect to a dangerous website. The path (`/payment-result`)
always comes from `BaseFeUrl`. Thus, each website must have the same path.

## 9. Payment status

```mermaid
stateDiagram-v2
    [*] --> Pending: Payment started
    Pending --> Paid: All checks are correct
    Pending --> Failed: Fail callback
    Pending --> Cancelled: Cancel callback
    Failed --> Paid: Later success callback, all checks are correct
    Cancelled --> Paid: Later success callback, all checks are correct
    Paid --> [*]
```

- `Paid` is the last status. A callback does not change a payment that is `Paid`.
- If a check is not correct, the payment keeps its status.

The `Payments` table holds this data:

| Column | Contents |
| --- | --- |
| `MerTxnId` | The `tran_id`. Each value is unique. |
| `PgTxnId` | The `val_id`. The API saves it when the payment is `Paid`. |
| `BankTrxId` | The transaction number from the bank. |
| `Amount`, `Currency` | The amount and `BDT`. |
| `Status` | `Pending`, `Paid`, `Failed` or `Cancelled`. |
| `PaymentProcessor` | `SSLCommerz`. |
| `PaymentFor` | 1 = `SingleJourney`, 2 = `RapidPass`, 3 = `WalletRecharge`. |
| `PaidAt` | The time of the payment, in UTC. |

## 10. Problems and results

| Problem | Response of the API | Payment status |
| --- | --- | --- |
| The amount is out of limits. | Status 400 with a message | No payment |
| SSLCommerz is not available at the start, or does not answer in 30 seconds. | Status 502 | No payment |
| A setting is empty or has the initial text. | Status 502 at the start | No payment |
| SSLCommerz is not available during validation, or does not answer in 30 seconds. | Result `error` | `Pending` |
| The API cannot save the result. | Result `error`, and no ticket or credit | Does not change |
| The validation result is not correct. | Result `failed` | Does not change |
| The risk level is not 0. | Result `failed`, and a warning in the log | Does not change |
| The passenger closes the browser before the callback. | No callback occurs | `Pending` |
| The same callback occurs again, after the first is complete. | Result `success` | `Paid` |

> **Caution:** A payment with a risk level that is not 0 can contain real money. The API cannot release this payment.
> Find the warning in the log. Then refund the payment in the SSLCommerz merchant panel.

## 11. Settings

> **Caution:** Do not write the store ID or the store password in `appsettings.json`. Use user secrets on your computer.
> Use environment variables on the server.

| Setting | Sandbox value |
| --- | --- |
| `SSLCommerz:StoreId` | Your store ID |
| `SSLCommerz:StorePassword` | Your store password |
| `SSLCommerz:ApiUrl` | `https://sandbox.sslcommerz.com/gwprocess/v4/api.php` |
| `SSLCommerz:ValidationApiUrl` | `https://sandbox.sslcommerz.com/validator/api/validationserverAPI.php` |
| `SSLCommerz:CallbackUrls:Success` | `/api/payment/sslcommerz/success` |
| `SSLCommerz:CallbackUrls:Fail` | `/api/payment/sslcommerz/fail` |
| `SSLCommerz:CallbackUrls:Cancel` | `/api/payment/sslcommerz/cancel` |
| `BaseFeUrl` | `http://localhost:4200/payment-result` |
| `Cors:AllowedOrigins` | The list of permitted websites |

Obey these rules:

- Write the full URL in `ApiUrl` and `ValidationApiUrl`. Start with `https://`.
- Do not add `?wsdl` to `ValidationApiUrl`. If you add it, SSLCommerz does not receive the `val_id`.
- Write only the path in the three callback settings. `appsettings.json` has the correct paths. Do not add them to the
  user secrets.
- In an environment variable name, replace `:` with `__`. Example: `SSLCommerz__StoreId`.

### How the API makes the callback URL

The API adds the callback path to the address that the Angular app called.

| The Angular app calls | Callback URL |
| --- | --- |
| `https://localhost:7246/api/` | `https://localhost:7246/api/payment/sslcommerz/success` |
| `https://<tunnel address>/api/` | `https://<tunnel address>/api/payment/sslcommerz/success` |

Thus, the same settings operate for the local website and for the public website. If the tunnel address changes, change
only the address in the Angular app.

If a proxy is on a different computer, add it to the trusted proxies in `Program.cs`. If you do not, the callback URL
starts with `http://`.

## 12. How to do a test in the sandbox

1. Set all the settings in section 11.
2. Start the API and the Angular app.
3. Log in as a passenger.
4. Recharge the wallet with 100 BDT.
5. Pay on the SSLCommerz sandbox page. Do not use a real card.
6. Make sure that the result page shows `status=success`.
7. Make sure that the wallet balance is 100 BDT more.
8. Do the test again, but cancel the payment. Make sure that the balance does not change.

The automatic tests are in
[`SSLCommerzPaymentTests`](../../SmartMetroService.Tests/IntegrationTests/SSLCommerzPaymentTests.cs). They do not
connect to SSLCommerz.

## 13. How to find a fault

| Symptom | Possible cause | What to do |
| --- | --- | --- |
| "An invalid request URI was provided" | A URL setting is not a full URL. | Write the full URL. Refer to section 11. |
| Status 502 at the start | The store data is incorrect, or a setting is empty. | Read the reason in the API log. |
| The result is always `failed`, and the log shows `INVALID_TRANSACTION` | `ValidationApiUrl` contains `?wsdl`. | Remove `?wsdl`. |
| The browser cannot open the callback | The API or the tunnel does not operate. | Start the API and the tunnel. Then start a new payment. |
| The passenger goes to the incorrect website | The website is not in `Cors:AllowedOrigins`. | Add the website to the list. |
| The result page is empty or not found | The website does not have the path in `BaseFeUrl`. | Add the page to the Angular app. |

After you change a setting, start the API again.

## 14. Known limits

- The API does not use the SSLCommerz server message (IPN). Thus, a payment stays `Pending` if the browser closes too
  early.
- Two callbacks at the same time can give the credit two times. Issue #32 will correct this.
- The API does not confirm the fail and cancel callbacks with SSLCommerz. Issue #41 will correct this.
- `GET api/payment/status/{transactionId}` does not examine the owner of the payment. Issue #27 will correct this.

## 15. AamarPay

AamarPay was the payment company before SSLCommerz. The API does not start new payments with AamarPay. The old callbacks
(`api/payment/success`, `fail` and `cancel`) can only complete old AamarPay payments. They cannot complete an SSLCommerz
payment.

## 16. Related documents

- [ADR 0005](../adr/0005-sslcommerz-online-payments.md): the reasons for this design
- [Payment callbacks contract](../contracts/payment-callbacks.md): information for the Angular developer
- [State machines](./state-machines.md): all status changes
- [Known gaps](./known-gaps.md): all known problems
