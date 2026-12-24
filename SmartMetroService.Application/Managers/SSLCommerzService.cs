using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace SmartMetroService.Application.Managers;

public class SSLCommerzService : ISSLCommerzService
{
    public const string HttpClientName = "SSLCommerz";

    // SSLCommerz's limits for total_amount, in BDT.
    private const int MinimumAmount = 10;
    private const int MaximumAmount = 500_000;
    private const int MaxCustomerNameLength = 50;
    private const string UnavailableMessage = "The payment gateway is not available. Please try again later.";

    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<SSLCommerzService> _logger;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClientFactory;

    public SSLCommerzService(
        ILogger<SSLCommerzService> logger,
        IConfiguration configuration,
        IUnitOfWork unitOfWork,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _configuration = configuration;
        _unitOfWork = unitOfWork;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<string> InitiatePaymentAsync(PurchaseTicketRequestDto paymentRequest, PaymentReturnAddress returnAddress)
    {
        if (paymentRequest.Amount is < MinimumAmount or > MaximumAmount)
            throw new ValidationException($"Online payment must be between {MinimumAmount} and {MaximumAmount} BDT.");

        var user = await _unitOfWork.AccountRepository.GetUserByEmailAsync(paymentRequest.UserEmail)
            ?? throw new NotFoundException("User not found");

        // tran_id is limited to 30 characters, so a GUID does not fit.
        var tranId = Convert.ToHexString(RandomNumberGenerator.GetBytes(15));
        var paymentFor = paymentRequest.PaymentFor ?? PaymentFor.SingleJourney;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["store_id"] = GetSetting("StoreId"),
            ["store_passwd"] = GetSetting("StorePassword"),
            ["total_amount"] = paymentRequest.Amount.ToString(CultureInfo.InvariantCulture),
            ["currency"] = "BDT",
            ["tran_id"] = tranId,
            ["success_url"] = GetCallbackUrl("Success", returnAddress),
            ["fail_url"] = GetCallbackUrl("Fail", returnAddress),
            ["cancel_url"] = GetCallbackUrl("Cancel", returnAddress),
            ["cus_name"] = user.Name.Length > MaxCustomerNameLength ? user.Name[..MaxCustomerNameLength] : user.Name,
            ["cus_email"] = user.Email,
            ["cus_phone"] = user.PhoneNumber,
            // Mandatory for SSLCommerz, but we do not collect an address.
            ["cus_add1"] = "N/A",
            ["cus_city"] = "Dhaka",
            ["cus_postcode"] = "1000",
            ["cus_country"] = "Bangladesh",
            ["shipping_method"] = "NO",
            ["num_of_item"] = "1",
            ["product_name"] = GetProductName(paymentFor),
            ["product_category"] = "Transport",
            ["product_profile"] = "general"
        });

        var result = await SendAsync<SSLCommerzInitResponse>(
            client => client.PostAsync(GetSetting("ApiUrl"), form), "initiation");

        if (!string.Equals(result.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(result.GatewayPageUrl))
        {
            _logger.LogError("SSLCommerz refused to start a payment: {Reason}", result.FailedReason);
            throw new ApiException("The payment could not be started. Please try again later.", 502);
        }

        await SavePendingPaymentAsync(user, paymentRequest, paymentFor, tranId);

        return result.GatewayPageUrl;
    }

    public async Task<SSLCommerzValidationResponse> ValidatePaymentAsync(string valId)
    {
        var url = $"{GetSetting("ValidationApiUrl")}?val_id={Uri.EscapeDataString(valId)}"
            + $"&store_id={Uri.EscapeDataString(GetSetting("StoreId"))}"
            + $"&store_passwd={Uri.EscapeDataString(GetSetting("StorePassword"))}&v=1&format=json";

        return await SendAsync<SSLCommerzValidationResponse>(client => client.GetAsync(url), "validation");
    }

    private async Task<T> SendAsync<T>(Func<HttpClient, Task<HttpResponseMessage>> send, string operation)
    {
        try
        {
            using var response = await send(_httpClientFactory.CreateClient(HttpClientName));
            response.EnsureSuccessStatusCode();

            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync())
                ?? throw new JsonException("Empty response.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogError(ex, "SSLCommerz payment {Operation} failed", operation);
            throw new ApiException(UnavailableMessage, 502);
        }
    }

    private async Task SavePendingPaymentAsync(
        User user, PurchaseTicketRequestDto paymentRequest, PaymentFor paymentFor, string tranId)
    {
        await _unitOfWork.PaymentRepository.AddAsync(new Payment
        {
            UserId = user.Id,
            UserEmail = user.Email,
            MerTxnId = tranId,
            Amount = paymentRequest.Amount,
            Currency = "BDT",
            Status = "Pending",
            PaymentProcessor = PaymentProcessors.SSLCommerz,
            FromStationId = paymentRequest.FromStationId,
            ToStationId = paymentRequest.ToStationId,
            PaymentFor = (int)paymentFor,
            TicketType = (int)(paymentFor == PaymentFor.RapidPass ? TicketType.RapidPass : TicketType.SingleJourney)
        });

        await _unitOfWork.CompleteAsync();
    }

    // The setting is a path, joined to the address the client called this API on, so one configuration serves localhost,
    // a tunnel and the deployed API. A full URL in the setting is used as it is.
    // SSLCommerz posts the browser back to this URL as given, so the query tells the callback which front end to return to.
    private string GetCallbackUrl(string key, PaymentReturnAddress returnAddress)
    {
        var setting = GetSetting($"CallbackUrls:{key}");
        var url = setting.StartsWith('/') ? returnAddress.ApiBaseUrl + setting : setting;

        return returnAddress.FrontendOrigin is null
            ? url
            : $"{url}?origin={Uri.EscapeDataString(returnAddress.FrontendOrigin)}";
    }

    private static string GetProductName(PaymentFor paymentFor) => paymentFor switch
    {
        PaymentFor.WalletRecharge => "Wallet recharge",
        PaymentFor.RapidPass => "RapidPass",
        _ => "Metro ticket"
    };

    // Read on use, not in the constructor: a missing key must not break wallet purchases, which share PaymentService.
    private string GetSetting(string key)
    {
        var value = _configuration[$"SSLCommerz:{key}"];

        // appsettings.json holds "[See User Secret]" for a key that has not been set.
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('['))
        {
            _logger.LogError("SSLCommerz:{Key} is not configured", key);
            throw new ApiException(UnavailableMessage, 502);
        }

        return value;
    }
}
