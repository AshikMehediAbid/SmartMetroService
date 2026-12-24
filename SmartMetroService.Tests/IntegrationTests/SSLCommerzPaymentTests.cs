using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SmartMetroService.Application.Managers;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Domain.Enums;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

// Runs the real payment code and replaces only the gateways' HTTP replies.
public sealed class PaymentGatewayTestFactory : WebApplicationFactory<Program>
{
    public const string StorePassword = "test-store-password";

    public FakeGateway Gateway { get; } = new();
    public CapturedLogs Logs { get; } = new();
    public PaidSaveFailure PaidSave { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BaseFeUrl"] = "https://frontend.test/payment",
            ["Cors:AllowedOrigins:0"] = "https://frontend.test",
            ["Cors:AllowedOrigins:1"] = "https://public.test/",
            ["SSLCommerz:StoreId"] = "test-store",
            ["SSLCommerz:StorePassword"] = StorePassword,
            ["SSLCommerz:ApiUrl"] = "https://sslcommerz.test/init",
            ["SSLCommerz:ValidationApiUrl"] = "https://sslcommerz.test/validate",
            ["SSLCommerz:CallbackUrls:Success"] = "/api/payment/sslcommerz/success",
            ["SSLCommerz:CallbackUrls:Fail"] = "/api/payment/sslcommerz/fail",
            ["SSLCommerz:CallbackUrls:Cancel"] = "/api/payment/sslcommerz/cancel",
            ["AamarPay:ValidationApiUrl"] = "https://aamarpay.test/validate"
        }));
        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(Options.DefaultName).ConfigurePrimaryHttpMessageHandler(() => Gateway);
            services.AddHttpClient(SSLCommerzService.HttpClientName,
                    client => client.DefaultRequestHeaders.Add(FakeGateway.NamedClientHeader, "yes"))
                .ConfigurePrimaryHttpMessageHandler(() => Gateway);
            services.ConfigureDbContext<MyApplicationDbContext>(options => options.AddInterceptors(PaidSave));
        });
    }
}

// Fails the save that marks a payment Paid, to stand in for a crash or timeout at the last step of a callback.
public sealed class PaidSaveFailure : SaveChangesInterceptor
{
    public bool Enabled { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Enabled && eventData.Context!.ChangeTracker.Entries<Payment>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.Status == "Paid"))
        {
            throw new InvalidOperationException("Simulated failure while saving the Paid status.");
        }

        return ValueTask.FromResult(result);
    }
}

// Collects every log line the host writes, including HttpClient's own request logging.
public sealed class CapturedLogs : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{formatter(state, exception)} {exception}");

    public void Dispose()
    {
    }
}

public sealed class FakeGateway : HttpMessageHandler
{
    // Set only on the named SSLCommerz client, so a test can tell which client sent a request.
    public const string NamedClientHeader = "X-Test-Named-Client";

    public string InitReply { get; set; } = "";
    public string ValidationReply { get; set; } = "";
    public HttpStatusCode StatusCode { get; set; }
    public bool TimesOut { get; set; }
    public Dictionary<string, string> InitForm { get; private set; } = [];
    public List<Uri> ValidationCalls { get; } = [];
    public List<bool> SentByNamedClient { get; } = [];

    public void Reset()
    {
        InitReply = """{"status":"SUCCESS","failedreason":"","GatewayPageURL":"https://sslcommerz.test/pay/abc"}""";
        ValidationReply = "";
        StatusCode = HttpStatusCode.OK;
        TimesOut = false;
        InitForm = [];
        ValidationCalls.Clear();
        SentByNamedClient.Clear();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // HttpClient reports its own timeout with this exception.
        if (TimesOut)
            throw new TaskCanceledException("Simulated gateway timeout.");

        SentByNamedClient.Add(request.Headers.Contains(NamedClientHeader));
        string reply;
        if (request.RequestUri!.AbsolutePath == "/init")
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            InitForm = form.ToDictionary(field => field.Key, field => field.Value.ToString());
            reply = InitReply;
        }
        else
        {
            ValidationCalls.Add(request.RequestUri);
            reply = ValidationReply;
        }

        return new HttpResponseMessage(StatusCode) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
    }

    // The factory disposes its handlers, but this one is shared by every test in the class.
    protected override void Dispose(bool disposing)
    {
    }
}

public class SSLCommerzPaymentTests : IClassFixture<PaymentGatewayTestFactory>, IAsyncLifetime
{
    private const string TranId = "0123456789ABCDEF0123456789ABCD";
    private const string RefusedMessage = "The payment could not be started. Please try again later.";
    private const string UnavailableMessage = "The payment gateway is not available. Please try again later.";

    private readonly PaymentGatewayTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _userId = Guid.NewGuid();
    private string Email => $"pay-{_userId:N}@example.com";
    private int _fromStationId;
    private int _toStationId;

    public SSLCommerzPaymentTests(PaymentGatewayTestFactory factory)
    {
        _factory = factory;
        _factory.Gateway.Reset();
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
        await new DatabaseSeeder(db, new CapturingLogger<DatabaseSeeder>()).SeedAsync();

        // Uttara North -> Pallabi costs 30 taka (ADR 0002).
        _fromStationId = (await db.Stations.SingleAsync(s => s.StationName == "Uttara North")).StationId;
        _toStationId = (await db.Stations.SingleAsync(s => s.StationName == "Pallabi")).StationId;

        db.Users.Add(new User
        {
            Id = _userId,
            Name = "Online Payment Test",
            Email = Email,
            PhoneNumber = $"+8801{Random.Shared.Next(100000000, 999999999)}",
            HashedPassword = "not-a-real-hash",
            UserRole = UserRole.User,
            IsEmailVerified = true
        });
        db.UserWallets.Add(new UserWallet { UserId = _userId.ToString(), Balance = 5 });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task OnlinePurchase_ReturnsGatewayUrlAndSavesPendingPaymentWithServerFare()
    {
        var response = await PurchaseAsync(PaymentFor.SingleJourney, amount: 1);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("https://sslcommerz.test/pay/abc", body.GetProperty("url").GetString());

        var payment = await GetPaymentAsync();
        Assert.Equal("Pending", payment.Status);
        Assert.Equal("SSLCommerz", payment.PaymentProcessor);
        Assert.Equal(30m, payment.Amount);
        Assert.Equal(_userId, payment.UserId);

        var form = _factory.Gateway.InitForm;
        Assert.Equal("30", form["total_amount"]);
        Assert.Equal("BDT", form["currency"]);
        Assert.Equal(payment.MerTxnId, form["tran_id"]);
        Assert.InRange(form["tran_id"].Length, 1, 30);
        Assert.Equal(PaymentGatewayTestFactory.StorePassword, form["store_passwd"]);
        Assert.Equal("http://localhost/api/payment/sslcommerz/success", form["success_url"]);
        Assert.Equal("http://localhost/api/payment/sslcommerz/fail", form["fail_url"]);
        Assert.Equal("http://localhost/api/payment/sslcommerz/cancel", form["cancel_url"]);
    }

    [Theory]
    [InlineData("https://localhost:7246", null, "https://localhost:7246")]
    [InlineData("http://tunnel.test", "https", "https://tunnel.test")] // a tunnel calls us over HTTP and forwards the scheme
    [InlineData("http://localhost:5218", null, "http://localhost:5218")]
    public async Task CallbackUrls_UseTheAddressTheClientCalled(string calledOn, string? forwardedProto, string expectedBase)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(calledOn) });
        if (forwardedProto is not null)
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedProto);

        var response = await PurchaseAsync(PaymentFor.WalletRecharge, amount: 30, client: client, origin: "https://public.test");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var form = _factory.Gateway.InitForm;
        const string query = "?origin=https%3A%2F%2Fpublic.test";
        Assert.Equal($"{expectedBase}/api/payment/sslcommerz/success{query}", form["success_url"]);
        Assert.Equal($"{expectedBase}/api/payment/sslcommerz/fail{query}", form["fail_url"]);
        Assert.Equal($"{expectedBase}/api/payment/sslcommerz/cancel{query}", form["cancel_url"]);
    }

    [Fact]
    public async Task CallbackUrls_ThatAreFullUrls_AreUsedAsTheyAre()
    {
        using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SSLCommerz:CallbackUrls:Success"] = "https://fixed.test/callback"
            })));
        using var client = host.CreateClient();

        await PurchaseAsync(PaymentFor.WalletRecharge, amount: 30, client: client);

        Assert.Equal("https://fixed.test/callback", _factory.Gateway.InitForm["success_url"]);
    }

    [Fact]
    public async Task OnlineTicket_FromPurchaseToCallback_CreatesTheTicketThatWasBought()
    {
        await PurchaseAsync(PaymentFor.SingleJourney, amount: 1);
        var tranId = _factory.Gateway.InitForm["tran_id"];
        _factory.Gateway.ValidationReply = ValidationReply(tranId: tranId);

        AssertRedirect(await PostCallbackAsync("success", tranId: tranId), "success", tranId);

        var ticket = await QueryAsync(db => db.Tickets.SingleAsync());
        Assert.Equal(_userId, ticket.UserId);
        Assert.Equal(30, ticket.Fare);
        Assert.Equal(TicketType.SingleJourney, ticket.TicketType);
        Assert.Equal(_fromStationId, ticket.FromStationId);
        Assert.Equal(_toStationId, ticket.ToStationId);
        Assert.Equal(5d, await GetBalanceAsync(), 6);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(500_000)]
    public async Task OnlineRecharge_FromPurchaseToCallback_CreditsTheWallet(int amount)
    {
        var response = await PurchaseAsync(PaymentFor.WalletRecharge, amount);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tranId = _factory.Gateway.InitForm["tran_id"];
        _factory.Gateway.ValidationReply = ValidationReply(tranId: tranId, amount: $"{amount}.00");

        AssertRedirect(await PostCallbackAsync("success", tranId: tranId), "success", tranId);

        Assert.Equal(5d + amount, await GetBalanceAsync(), 6);
        Assert.Equal(0, await QueryAsync(db => db.Tickets.CountAsync()));
    }

    [Theory]
    [InlineData("https://public.test", "https://public.test/payment")]
    [InlineData("https://frontend.test", "https://frontend.test/payment")]
    [InlineData("https://evil.test", "https://frontend.test/payment")]
    [InlineData(null, "https://frontend.test/payment")]
    public async Task Callback_ReturnsToTheFrontEndThatStartedThePayment(string? origin, string resultUrl)
    {
        await PurchaseAsync(PaymentFor.WalletRecharge, amount: 30, origin: origin);
        var form = _factory.Gateway.InitForm;
        _factory.Gateway.ValidationReply = ValidationReply(tranId: form["tran_id"]);

        // Posts to the exact URLs SSLCommerz was given, as the browser would.
        foreach (var (field, status) in new[] { ("fail_url", "failed"), ("cancel_url", "cancelled"), ("success_url", "success") })
        {
            Assert.DoesNotContain("evil.test", form[field]);
            var response = await _client.PostAsync(new Uri(form[field]).PathAndQuery, new FormUrlEncodedContent(
                new Dictionary<string, string> { ["tran_id"] = form["tran_id"], ["val_id"] = "val-1" }));

            Assert.Equal($"{resultUrl}?transactionId={form["tran_id"]}&status={status}", response.Headers.Location?.ToString());
        }
    }

    [Theory]
    [InlineData("https://evil.test")]
    [InlineData("https://public.test.evil.test")]
    [InlineData("https://public.test@evil.test")]
    [InlineData("//evil.test")]
    public async Task Callback_WithAnUnknownOrigin_RedirectsToTheDefaultFrontEnd(string origin)
    {
        var response = await _client.PostAsync($"/api/payment/sslcommerz/fail?origin={Uri.EscapeDataString(origin)}",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["tran_id"] = TranId }));

        AssertRedirect(response, "failed");
    }

    [Fact]
    public async Task OnlineRapidPass_IsSavedAsRapidPass()
    {
        await PurchaseAsync(PaymentFor.RapidPass, amount: 100);

        var payment = await GetPaymentAsync();
        Assert.Equal((int)PaymentFor.RapidPass, payment.PaymentFor);
        Assert.Equal((int)TicketType.RapidPass, payment.TicketType);
        Assert.Equal("RapidPass", _factory.Gateway.InitForm["product_name"]);
    }

    [Fact]
    public async Task Purchase_ForAnUnknownPurpose_IsRejected_SoItCannotSkipTheServerFare()
    {
        var response = await PurchaseAsync((PaymentFor)99, amount: 10);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Unknown payment purpose.", await GetMessageAsync(response));
        Assert.Empty(_factory.Gateway.InitForm);
        Assert.Equal(0, await CountPaymentsAsync());
    }

    [Theory]
    [InlineData(9)]
    [InlineData(500_001)]
    public async Task Recharge_OutsideGatewayLimits_IsRejectedWithoutPayment(int amount)
    {
        var response = await PurchaseAsync(PaymentFor.WalletRecharge, amount);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Online payment must be between 10 and 500000 BDT.", await GetMessageAsync(response));
        Assert.Empty(_factory.Gateway.InitForm);
        Assert.Equal(0, await CountPaymentsAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"FAILED","failedreason":"Store Credential Error","GatewayPageURL":""}""", RefusedMessage)]
    [InlineData(HttpStatusCode.OK, """{"status":"FAILED","GatewayPageURL":"https://sslcommerz.test/pay/abc"}""", RefusedMessage)]
    [InlineData(HttpStatusCode.OK, """{"status":"SUCCESS","GatewayPageURL":""}""", RefusedMessage)]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>", UnavailableMessage)]
    [InlineData(HttpStatusCode.InternalServerError, "{}", UnavailableMessage)]
    public async Task OnlinePurchase_WhenGatewayFails_SavesNothingAndHidesTheReason(HttpStatusCode statusCode, string reply, string message)
    {
        _factory.Gateway.StatusCode = statusCode;
        _factory.Gateway.InitReply = reply;

        var response = await PurchaseAsync(PaymentFor.SingleJourney, amount: 1);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(message, await GetMessageAsync(response));
        Assert.Equal(0, await CountPaymentsAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[See User Secret]")]
    public async Task WithoutGatewaySettings_OnlinePurchaseFailsCleanlyAndWalletPurchaseStillWorks(string storeId)
    {
        using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["SSLCommerz:StoreId"] = storeId })));
        using var client = host.CreateClient();
        await QueryAsync(db => db.UserWallets.ExecuteUpdateAsync(s => s.SetProperty(w => w.Balance, 100)));

        var online = await PurchaseAsync(PaymentFor.SingleJourney, amount: 1, client: client);
        Assert.Equal(HttpStatusCode.BadGateway, online.StatusCode);
        Assert.Equal(UnavailableMessage, await GetMessageAsync(online));

        var wallet = await PurchaseAsync(PaymentFor.SingleJourney, amount: 1, PaymentMethod.AccountBalance, client);
        Assert.Equal(HttpStatusCode.OK, wallet.StatusCode);
        Assert.Equal(70d, await GetBalanceAsync(), 6);

        Assert.Empty(_factory.Gateway.InitForm);
        Assert.Equal(0, await CountPaymentsAsync());
    }

    [Fact]
    public async Task GatewayRequests_UseTheClientWithThe30SecondLimit()
    {
        await PurchaseAsync(PaymentFor.WalletRecharge, amount: 30);
        var tranId = _factory.Gateway.InitForm["tran_id"];
        _factory.Gateway.ValidationReply = ValidationReply(tranId: tranId);
        await PostCallbackAsync("success", tranId: tranId);

        Assert.Equal([true, true], _factory.Gateway.SentByNamedClient);
        using var client = _factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(SSLCommerzService.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }

    [Fact]
    public async Task StorePassword_IsNeverLogged()
    {
        await PurchaseAsync(PaymentFor.SingleJourney, amount: 1);
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.StatusCode = HttpStatusCode.ServiceUnavailable;
        await PostCallbackAsync("success");
        _factory.Gateway.StatusCode = HttpStatusCode.OK;
        _factory.Gateway.ValidationReply = ValidationReply();
        await PostCallbackAsync("success");

        // The first check proves that HttpClient's request logging was captured at all.
        Assert.Contains(_factory.Logs.Lines, line => line.Contains("sslcommerz.test/validate"));
        Assert.DoesNotContain(_factory.Logs.Lines, line => line.Contains(PaymentGatewayTestFactory.StorePassword));
    }

    [Theory]
    [InlineData("VALID")]
    [InlineData("VALIDATED")]
    public async Task Success_ForTicket_CreatesOneTicketEvenWhenRepeated(string status)
    {
        await AddPaymentAsync(PaymentFor.SingleJourney, amount: 30);
        _factory.Gateway.ValidationReply = ValidationReply(status: status);

        var first = await PostCallbackAsync("success");
        var second = await PostCallbackAsync("success");

        AssertRedirect(first, "success");
        AssertRedirect(second, "success");

        var payment = await GetPaymentAsync();
        Assert.Equal("Paid", payment.Status);
        Assert.Equal("val-1", payment.PgTxnId);
        Assert.Equal("bank-1", payment.BankTrxId);
        Assert.NotNull(payment.PaidAt);
        Assert.True(payment.TicketGenerated);

        var ticket = await QueryAsync(db => db.Tickets.SingleAsync(t => t.UserId == _userId));
        Assert.Equal(30, ticket.Fare);
        Assert.Equal(_fromStationId, ticket.FromStationId);
        Assert.Equal(_toStationId, ticket.ToStationId);

        // The reply is checked with the val_id the browser brought; a Paid payment is not validated again.
        var call = Assert.Single(_factory.Gateway.ValidationCalls);
        var query = QueryHelpers.ParseQuery(call.Query);
        Assert.Equal("val-1", query["val_id"]);
        Assert.Equal("test-store", query["store_id"]);
        Assert.Equal(PaymentGatewayTestFactory.StorePassword, query["store_passwd"]);
        Assert.Equal("json", query["format"]);
    }

    [Fact]
    public async Task Callback_EscapesValuesFromTheBrowser()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.ValidationReply = ValidationReply(status: "INVALID_TRANSACTION");

        await PostCallbackAsync("success", valId: "a&store_id=other");
        var query = QueryHelpers.ParseQuery(Assert.Single(_factory.Gateway.ValidationCalls).Query);
        Assert.Equal("a&store_id=other", query["val_id"]);
        Assert.Equal("test-store", query["store_id"]);

        var response = await PostCallbackAsync("fail", tranId: "x&status=success");
        Assert.Equal("https://frontend.test/payment?transactionId=x%26status%3Dsuccess&status=failed",
            response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Success_ForAnUnknownTransaction_IsNotValidated()
    {
        AssertRedirect(await PostCallbackAsync("success"), "failed");

        Assert.Empty(_factory.Gateway.ValidationCalls);
    }

    [Fact]
    public async Task Success_ForRecharge_CreditsTheWalletOnceEvenWhenRepeated()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.ValidationReply = ValidationReply();

        await PostCallbackAsync("success");
        await PostCallbackAsync("success");

        Assert.Equal("Paid", (await GetPaymentAsync()).Status);
        Assert.Equal(35d, await GetBalanceAsync(), 6);
        Assert.Equal(0, await QueryAsync(db => db.Tickets.CountAsync()));
    }

    [Fact]
    public async Task Success_ForRapidPass_CreatesOneRapidPassTypeTicketEvenWhenRepeated()
    {
        await AddPaymentAsync(PaymentFor.RapidPass, amount: 100);
        _factory.Gateway.ValidationReply = ValidationReply(amount: "100.00");

        AssertRedirect(await PostCallbackAsync("success"), "success");
        AssertRedirect(await PostCallbackAsync("success"), "success");

        var ticket = Assert.Single(await QueryAsync(db => db.Tickets.Where(t => t.UserId == _userId).ToListAsync()));
        Assert.Equal(TicketType.RapidPass, ticket.TicketType);
        Assert.Equal("Paid", (await GetPaymentAsync()).Status);
    }

    [Theory]
    [InlineData(PaymentFor.WalletRecharge)]
    [InlineData(PaymentFor.SingleJourney)]
    public async Task Success_WhenTheFinalSaveFails_LeavesNoCreditOrTicket_AndTheRetryCompletesOnce(PaymentFor paymentFor)
    {
        var creditsWallet = paymentFor == PaymentFor.WalletRecharge;
        await AddPaymentAsync(paymentFor, amount: 30);
        _factory.Gateway.ValidationReply = ValidationReply();

        _factory.PaidSave.Enabled = true;
        try
        {
            var failed = await PostCallbackAsync("success");

            Assert.Equal("https://frontend.test/payment?status=error", failed.Headers.Location?.ToString());
            Assert.Equal("Pending", (await GetPaymentAsync()).Status);
            Assert.Equal(5d, await GetBalanceAsync(), 6);
            Assert.Equal(0, await QueryAsync(db => db.Tickets.CountAsync()));
        }
        finally
        {
            _factory.PaidSave.Enabled = false;
        }

        AssertRedirect(await PostCallbackAsync("success"), "success");
        AssertRedirect(await PostCallbackAsync("success"), "success");

        Assert.Equal("Paid", (await GetPaymentAsync()).Status);
        Assert.Equal(creditsWallet ? 35d : 5d, await GetBalanceAsync(), 6);
        Assert.Equal(creditsWallet ? 0 : 1, await QueryAsync(db => db.Tickets.CountAsync()));
    }

    [Fact]
    public async Task Success_AcceptsNumbersInTheReply()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.ValidationReply = ValidationReply(amount: "30.00", risk: "0", quoteNumbers: false);

        AssertRedirect(await PostCallbackAsync("success"), "success");

        Assert.Equal(35d, await GetBalanceAsync(), 6);
    }

    public static TheoryData<string, string> RejectedReplies => new()
    {
        { "invalid transaction", """{"status":"INVALID_TRANSACTION"}""" },
        { "failed", ValidationReply(status: "FAILED") },
        { "lower amount", ValidationReply(amount: "10.00") },
        { "higher amount", ValidationReply(amount: "300.00") },
        { "no amount", """{"status":"VALID","tran_id":"0123456789ABCDEF0123456789ABCD","currency_type":"BDT","risk_level":"0"}""" },
        { "no risk level", """{"status":"VALID","tran_id":"0123456789ABCDEF0123456789ABCD","amount":"30.00","currency_type":"BDT"}""" },
        { "another currency", ValidationReply(currency: "USD") },
        { "another payment's val_id", ValidationReply(tranId: "ANOTHER-PAYMENT") },
        { "high risk", ValidationReply(risk: "1") },
        { "high risk as a number", ValidationReply(risk: "1", quoteNumbers: false) }
    };

    [Theory]
    [MemberData(nameof(RejectedReplies))]
    public async Task Success_WhenValidationDoesNotMatch_GivesNothing(string reason, string reply)
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.ValidationReply = reply;

        AssertRedirect(await PostCallbackAsync("success"), "failed");

        Assert.True((await GetPaymentAsync()).Status == "Pending", $"Payment changed for: {reason}");
        Assert.Equal(5d, await GetBalanceAsync(), 6);
    }

    [Fact]
    public async Task Success_WhenValidationIsUnavailable_RedirectsWithErrorAndCanBeRetried()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.StatusCode = HttpStatusCode.ServiceUnavailable;

        var response = await PostCallbackAsync("success");

        Assert.Equal("https://frontend.test/payment?status=error", response.Headers.Location?.ToString());
        Assert.Equal("Pending", (await GetPaymentAsync()).Status);

        _factory.Gateway.StatusCode = HttpStatusCode.OK;
        _factory.Gateway.ValidationReply = ValidationReply();
        AssertRedirect(await PostCallbackAsync("success"), "success");
        Assert.Equal(35d, await GetBalanceAsync(), 6);
    }

    [Fact]
    public async Task GatewayTimeout_AtTheStart_SavesNothing()
    {
        _factory.Gateway.TimesOut = true;

        var response = await PurchaseAsync(PaymentFor.SingleJourney, amount: 1);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(UnavailableMessage, await GetMessageAsync(response));
        Assert.Equal(0, await CountPaymentsAsync());
    }

    [Fact]
    public async Task GatewayTimeout_DuringValidation_RedirectsWithErrorAndStaysPending()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.TimesOut = true;

        var response = await PostCallbackAsync("success");

        Assert.Equal("https://frontend.test/payment?status=error", response.Headers.Location?.ToString());
        Assert.Equal("Pending", (await GetPaymentAsync()).Status);
        Assert.Equal(5d, await GetBalanceAsync(), 6);
    }

    [Fact]
    public async Task Success_ForAnAamarPayPayment_IsNotValidatedWithSslCommerz()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30, processor: PaymentProcessors.AamarPay);
        _factory.Gateway.ValidationReply = ValidationReply();

        AssertRedirect(await PostCallbackAsync("success"), "failed");

        Assert.Empty(_factory.Gateway.ValidationCalls);
        Assert.Equal("Pending", (await GetPaymentAsync()).Status);
    }

    [Fact]
    public async Task Success_WithoutValId_GivesNothing()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);

        AssertRedirect(await PostCallbackAsync("success", valId: null), "failed");

        Assert.Empty(_factory.Gateway.ValidationCalls);
        Assert.Equal("Pending", (await GetPaymentAsync()).Status);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("fail")]
    [InlineData("cancel")]
    public async Task Callback_WithoutTransactionId_RedirectsWithError(string route)
    {
        var response = await _client.PostAsync($"/api/payment/sslcommerz/{route}",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["status"] = "x" }));

        Assert.Equal("https://frontend.test/payment?status=error", response.Headers.Location?.ToString());
    }

    [Theory]
    [InlineData("fail", "Failed", "failed")]
    [InlineData("cancel", "Cancelled", "cancelled")]
    public async Task FailAndCancel_SetTheStatusButNeverChangeAPaidPayment(string route, string storedStatus, string redirectStatus)
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);

        AssertRedirect(await PostCallbackAsync(route), redirectStatus);
        Assert.Equal(storedStatus, (await GetPaymentAsync()).Status);

        _factory.Gateway.ValidationReply = ValidationReply();
        await PostCallbackAsync("success");
        await PostCallbackAsync(route);
        Assert.Equal("Paid", (await GetPaymentAsync()).Status);
        Assert.Equal(35d, await GetBalanceAsync(), 6);
    }

    [Fact]
    public async Task AamarPayCallback_CannotFinalizeAnSslCommerzPayment()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30);
        _factory.Gateway.ValidationReply = $$"""{"pay_status":"Successful","mer_txnid":"{{TranId}}","amount":"30.00"}""";

        var response = await _client.PostAsync("/api/payment/success",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["mer_txnid"] = TranId }));

        AssertRedirect(response, "failed");
        Assert.Equal("Pending", (await GetPaymentAsync()).Status);
        Assert.Equal(5d, await GetBalanceAsync(), 6);
    }

    [Fact]
    public async Task AamarPayCallback_StillFinalizesItsOwnPayment()
    {
        await AddPaymentAsync(PaymentFor.WalletRecharge, amount: 30, processor: PaymentProcessors.AamarPay);
        _factory.Gateway.ValidationReply = JsonSerializer.Serialize(new
        {
            pay_status = "Successful",
            mer_txnid = TranId,
            amount = "30.00",
            pg_txnid = "pg-1",
            bank_trxid = "bank-1",
            payment_processor = "bKash"
        });

        for (var i = 0; i < 2; i++)
        {
            var response = await _client.PostAsync("/api/payment/success",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["mer_txnid"] = TranId }));
            AssertRedirect(response, "success");
        }

        var payment = await GetPaymentAsync();
        Assert.Equal("Paid", payment.Status);
        Assert.Equal("pg-1", payment.PgTxnId);
        Assert.Equal("bKash", payment.PaymentProcessor);
        Assert.Equal(35d, await GetBalanceAsync(), 6);
    }

    private static string ValidationReply(string status = "VALID", string tranId = TranId, string amount = "30.00",
        string currency = "BDT", string risk = "0", bool quoteNumbers = true)
    {
        var quote = quoteNumbers ? "\"" : "";

        return $$"""
            {"status":"{{status}}","tran_id":"{{tranId}}","val_id":"val-1","amount":{{quote}}{{amount}}{{quote}},
             "currency":"BDT","currency_type":"{{currency}}","bank_tran_id":"bank-1","risk_level":{{quote}}{{risk}}{{quote}}}
            """;
    }

    private Task<HttpResponseMessage> PurchaseAsync(PaymentFor paymentFor, int amount,
        PaymentMethod method = PaymentMethod.Online, HttpClient? client = null, string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/payment")
        {
            Content = JsonContent.Create(new PurchaseTicketRequestDto
            {
                FromStationId = _fromStationId,
                ToStationId = _toStationId,
                UserEmail = Email,
                Amount = amount,
                PaymentMethod = method,
                PaymentFor = paymentFor
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GenerateJwtToken());
        if (origin is not null)
            request.Headers.Add("Origin", origin);

        return (client ?? _client).SendAsync(request);
    }

    private Task<HttpResponseMessage> PostCallbackAsync(string route, string? valId = "val-1", string tranId = TranId)
    {
        var form = new Dictionary<string, string> { ["tran_id"] = tranId };
        if (valId is not null)
            form["val_id"] = valId;

        return _client.PostAsync($"/api/payment/sslcommerz/{route}", new FormUrlEncodedContent(form));
    }

    private static void AssertRedirect(HttpResponseMessage response, string status, string tranId = TranId)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"https://frontend.test/payment?transactionId={tranId}&status={status}", response.Headers.Location?.ToString());
    }

    private static async Task<string?> GetMessageAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString();

    private async Task AddPaymentAsync(PaymentFor paymentFor, decimal amount, string processor = PaymentProcessors.SSLCommerz)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Payments.Add(new Payment
        {
            UserId = _userId,
            UserEmail = Email,
            MerTxnId = TranId,
            Amount = amount,
            PaymentProcessor = processor,
            FromStationId = _fromStationId,
            ToStationId = _toStationId,
            PaymentFor = (int)paymentFor,
            TicketType = (int)(paymentFor == PaymentFor.RapidPass ? TicketType.RapidPass : TicketType.SingleJourney)
        });
        await db.SaveChangesAsync();
    }

    private async Task<T> QueryAsync<T>(Func<MyApplicationDbContext, Task<T>> query)
    {
        using var scope = _factory.Services.CreateScope();

        return await query(scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>());
    }

    private Task<Payment> GetPaymentAsync() => QueryAsync(db => db.Payments.SingleAsync());

    private Task<int> CountPaymentsAsync() => QueryAsync(db => db.Payments.CountAsync());

    private Task<double> GetBalanceAsync() =>
        QueryAsync(db => db.UserWallets.Where(w => w.UserId == _userId.ToString()).Select(w => w.Balance).SingleAsync());

    private string GenerateJwtToken()
    {
        var config = _factory.Services.GetRequiredService<IConfiguration>();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!));
        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"],
            audience: config["Jwt:Audience"],
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, _userId.ToString()),
                new Claim(ClaimTypes.Email, Email),
                new Claim(ClaimTypes.Role, "User")
            ],
            expires: DateTime.UtcNow.AddMinutes(3),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
