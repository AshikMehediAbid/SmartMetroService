using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using SmartMetroService.Api.Configurations;
using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Models;
using System.Security.Claims;

namespace SmartMetroService.Api.Controllers;

[Route("api/payment")]
[ApiController]
public class PaymentController : ControllerBase
{
    private IPaymentService _paymentService;

    private readonly ILogger<PaymentController> _logger;
    private readonly IConfiguration _configuration;
    private readonly string BASEURL;

    public PaymentController(IPaymentService paymentService, ILogger<PaymentController> logger, IConfiguration configuration)
    {
        _paymentService = paymentService;
        _logger = logger;
        _configuration = configuration;
        BASEURL = _configuration.GetValue<string>("BaseFeUrl")!;
    }

    [HttpPost]
    [Route("")]
    [Authorize]
    public async Task<IActionResult> PurchaseTicket([FromBody] PurchaseTicketRequestDto request)
    {
        try
        {
            var userEmail = User.FindFirstValue(ClaimTypes.Email);
            if (string.IsNullOrWhiteSpace(userEmail)
                || !string.Equals(userEmail, request.UserEmail, StringComparison.OrdinalIgnoreCase))
            {
                return Unauthorized(new { message = "Invalid User" });
            }

            var url = await _paymentService.CompletePaymentAsync(request, FindAllowedOrigin(Request.Headers.Origin));

            return Ok(new { message = "Payment successful", url = url });
        }
        catch (ApiException ex)
        {
            return StatusCode(ex.StatusCode, new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Payment initiation failed for {Email}", request.UserEmail);
            return BadRequest(new { message = ex.Message });
        }
    }


    [HttpPost("success")]
    [AllowAnonymous]
    public async Task<IActionResult> Success([FromForm] string mer_txnid)
    {
        try
        {
            _logger.LogInformation("Payment Success callback received for Transaction: {TransactionId}", mer_txnid);

            if (string.IsNullOrEmpty(mer_txnid))
            {
                return BadRequest(new
                {
                    Success = false,
                    Message = "Invalid transaction ID"
                });
            }

            AamarPayValidationResponse validationResult = await _paymentService.ValidatePaymentAsync(mer_txnid);

            if (validationResult.PayStatus?.Equals(
                    "Successful",
                    StringComparison.OrdinalIgnoreCase) == true)
            {
                var finalized = await _paymentService.FinalizePaymentAsync(mer_txnid, validationResult);

                return Redirect($"{BASEURL}?transactionId={mer_txnid}&status={(finalized ? "success" : "failed")}");
            }

            return Redirect($"{BASEURL}?transactionId={mer_txnid}&status=failed");

        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error processing success callback for {TransactionId}",
                mer_txnid);

            return Redirect(
                $"{BASEURL}?status=error");
        }
    }

    [HttpPost("fail")]
    [AllowAnonymous]
    public async Task<IActionResult> FailAsync([FromForm] string mer_txnid)
    {
        _logger.LogWarning("Payment Failed for Transaction: {TransactionId}", mer_txnid);

        await _paymentService.UpdatePaymentStatusAsync(mer_txnid, "Failed");
        return Redirect($"{BASEURL}?status=failed&transactionId={mer_txnid}");
    }

    [HttpPost("cancel")]
    [AllowAnonymous]
    public async Task<IActionResult> CancelAsync([FromForm] string mer_txnid)
    {
        _logger.LogInformation("Payment Cancelled for Transaction: {TransactionId}", mer_txnid);

        await _paymentService.UpdatePaymentStatusAsync(mer_txnid, "Cancelled");
        return Redirect($"{BASEURL}?status=cancelled&transactionId={mer_txnid}");
    }

    [HttpPost("sslcommerz/success")]
    [AllowAnonymous]
    public Task<IActionResult> SslCommerzSuccess(
        [FromForm(Name = "tran_id")] string? tranId, [FromForm(Name = "val_id")] string? valId, [FromQuery] string? origin) =>
        HandleSslCommerzCallbackAsync(tranId, origin, async id =>
            !string.IsNullOrEmpty(valId) && await _paymentService.FinalizeSslCommerzPaymentAsync(id, valId)
                ? "success"
                : "failed");

    [HttpPost("sslcommerz/fail")]
    [AllowAnonymous]
    public Task<IActionResult> SslCommerzFail([FromForm(Name = "tran_id")] string? tranId, [FromQuery] string? origin) =>
        HandleSslCommerzCallbackAsync(tranId, origin, async id =>
        {
            await _paymentService.UpdatePaymentStatusAsync(id, "Failed");
            return "failed";
        });

    [HttpPost("sslcommerz/cancel")]
    [AllowAnonymous]
    public Task<IActionResult> SslCommerzCancel([FromForm(Name = "tran_id")] string? tranId, [FromQuery] string? origin) =>
        HandleSslCommerzCallbackAsync(tranId, origin, async id =>
        {
            await _paymentService.UpdatePaymentStatusAsync(id, "Cancelled");
            return "cancelled";
        });

    // The passenger's browser is waiting on these routes, so every outcome is a redirect to the front end.
    private async Task<IActionResult> HandleSslCommerzCallbackAsync(
        string? tranId, string? origin, Func<string, Task<string>> getStatus)
    {
        var resultUrl = GetResultUrl(origin);

        if (string.IsNullOrEmpty(tranId))
        {
            return Redirect($"{resultUrl}?status=error");
        }

        try
        {
            var status = await getStatus(tranId);

            return Redirect($"{resultUrl}?transactionId={Uri.EscapeDataString(tranId)}&status={status}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing SSLCommerz callback for {TransactionId}", tranId);

            return Redirect($"{resultUrl}?status=error");
        }
    }

    // The same result page (the path of BaseFeUrl) on the front end the payment was started from. The origin comes from
    // the request, so only a configured one is used: otherwise this would redirect passengers to any site.
    private string GetResultUrl(string? origin) =>
        FindAllowedOrigin(origin) is { } allowedOrigin && Uri.TryCreate(BASEURL, UriKind.Absolute, out var baseUrl)
            ? allowedOrigin + baseUrl.AbsolutePath
            : BASEURL;

    private string? FindAllowedOrigin(string? origin) =>
        _configuration.GetAllowedOrigins().FirstOrDefault(allowed => string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase));


    [HttpGet("status/{merTxnId}")]
    [Authorize]
    public async Task<IActionResult> GetPaymentStatus(string merTxnId)
    {
        PaymentStatusResponseDto? payment = await _paymentService.GetPaymentStatusAsync(merTxnId);

        if (payment == null)
        {
            return NotFound(new
            {
                success = false,
                message = "Payment not found"
            });
        }

        return Ok(payment);
    }
}
