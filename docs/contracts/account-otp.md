# E-mail and OTP verification

**Issue:** #24

`GET api/account/verifyemail`, `POST api/account/Verify-otp` and `POST api/account/resend-otp`, all anonymous. Shapes and
validation: read the controller and its DTOs; do not copy them here.

What the code does not tell a client:

- Every success and handled error carries a `message` that can be shown to the passenger, except the 500 of `verifyemail`,
  which can still hold internal error text (known gap G7). The framework's automatic 400 (a missing `email` or `otp`, an
  unknown `type`) is a ProblemDetails body without `message`, so keep a fallback text.
- Always send `type`. Without it the request means `PASSWORD_RECOVERY`, so a good e-mail verification code is refused.
- An e-mail verification code works once. `Verify-otp` refuses it the second time, so do not retry a success there. It only
  checks a code of another type; it does not use it up.
- `verifyemail` does not check the code when the e-mail is already verified: any code gets a 200. That 200 means the
  e-mail is verified, not that the code was right.
- `Verify-otp` gives an unknown e-mail the same answer as a wrong code.
- `resend-otp` needs `otp` in the body but ignores its value; send an empty string. It always sends an e-mail
  verification code, whatever `type` says.
- `resend-otp` returns 500 when the mail could not be sent. No code reached the passenger, so let them try again.

Breaking changes for existing clients: `Verify-otp` and `resend-otp` returned a bare `true` or `false` on success and now
return the `ApiResponse` envelope with `message`. `resend-otp` returned 200 with `false` when the mail was not sent; that
is now a 500. `verifyemail` accepted any code; it now needs the right one.
