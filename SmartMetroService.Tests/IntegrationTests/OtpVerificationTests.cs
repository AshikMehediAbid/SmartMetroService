using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

// Runs the real OTP code and replaces only the SMTP sender.
public sealed class OtpTestFactory : WebApplicationFactory<Program>
{
    public FakeEmailService Email { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services => services.AddSingleton<IEmailService>(Email));
}

public sealed class FakeEmailService : IEmailService
{
    public bool Succeeds { get; set; }
    public Exception? Failure { get; set; }
    public List<(string Email, string Message)> Sent { get; } = [];

    public void Reset()
    {
        Succeeds = true;
        Failure = null;
        Sent.Clear();
    }

    public Task<bool> SendEmailAsync(string email, string subject, string message)
    {
        if (Failure is not null)
            throw Failure;

        Sent.Add((email, message));
        return Task.FromResult(Succeeds);
    }
}

// Stands in for a database failure while a code is checked.
public sealed class BrokenOtpService : IOTPService
{
    public const string Detail = "db-secret-detail";

    public Task<string> GenerateEmailVerificationOtp(string email) => throw new InvalidOperationException(Detail);
    public Task<string> GenerateOtpAsync(string email, OtpType type) => throw new InvalidOperationException(Detail);
    public Task<bool> ValidateOtpAsync(string email, string otp, OtpType type) => throw new InvalidOperationException(Detail);
    public Task<bool> VerifyOtpAsync(OtpVerificationDto dto) => throw new InvalidOperationException(Detail);
    public Task<bool> SendOtpToEmailAsync(OtpVerificationDto dto) => throw new InvalidOperationException(Detail);
}

public class OtpVerificationTests : IClassFixture<OtpTestFactory>, IAsyncLifetime
{
    private const string Code = "123456";
    private const string WrongCode = "654321";
    private const string InvalidOtpMessage = "The provided OTP is invalid or expired.";
    private const string NotSentMessage = "The OTP could not be sent. Please check your email address and try again.";

    private readonly OtpTestFactory _factory;
    private readonly HttpClient _client;
    private readonly string _email = $"otp-{Guid.NewGuid():N}@example.com";

    public OtpVerificationTests(OtpTestFactory factory)
    {
        _factory = factory;
        _factory.Email.Reset();
        _client = factory.CreateClient();
    }

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Name = "OTP Test",
            Email = _email,
            PhoneNumber = $"+8801{Random.Shared.Next(100000000, 999999999)}",
            HashedPassword = "not-a-real-hash"
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task VerifyEmail_WithTheRightCode_VerifiesTheUserAndUsesOnlyThatCode()
    {
        // An older code that is still live comes first, so matching on the e-mail alone would pick the wrong row.
        var olderId = await AddOtpAsync(WrongCode);
        var id = await AddOtpAsync(Code);

        var response = await VerifyEmailAsync(Code);

        await AssertMessageAsync(response, HttpStatusCode.OK, $"{_email}, Your email is verified.");
        Assert.True(await IsVerifiedAsync());
        Assert.True(await IsUsedAsync(id));
        Assert.False(await IsUsedAsync(olderId));
    }

    [Fact]
    public async Task VerifyEmail_WithAWrongCode_FailsAndChangesNothing()
    {
        var id = await AddOtpAsync(Code);

        await AssertMessageAsync(await VerifyEmailAsync(WrongCode), HttpStatusCode.BadRequest, InvalidOtpMessage);

        Assert.False(await IsVerifiedAsync());
        Assert.False(await IsUsedAsync(id));
    }

    [Theory]
    [InlineData("used")]
    [InlineData("expired")]
    [InlineData("another type")]
    [InlineData("another user")]
    public async Task VerifyEmail_WithACodeThatIsNotValidForThisUser_FailsAndChangesNothing(string problem)
    {
        var submittedId = problem switch
        {
            "used" => await AddOtpAsync(Code, isUsed: true),
            "expired" => await AddOtpAsync(Code, expiresInMinutes: -1),
            "another type" => await AddOtpAsync(Code, type: OtpType.PASSWORD_RECOVERY),
            _ => await AddOtpAsync(Code, email: "someone-else@example.com")
        };
        // A different code is live at the same time. It must not make the submitted one pass, nor be spent by it.
        var liveId = await AddOtpAsync(WrongCode);

        await AssertMessageAsync(await VerifyEmailAsync(Code), HttpStatusCode.BadRequest, InvalidOtpMessage);

        Assert.False(await IsVerifiedAsync());
        Assert.False(await IsUsedAsync(liveId));
        Assert.Equal(problem == "used", await IsUsedAsync(submittedId));
    }

    [Theory]
    [InlineData(Code)]
    [InlineData(WrongCode)]
    public async Task VerifyEmail_WhenTheEmailIsAlreadyVerified_SucceedsWithoutCheckingTheCode(string secondCode)
    {
        await AddOtpAsync(Code);
        Assert.Equal(HttpStatusCode.OK, (await VerifyEmailAsync(Code)).StatusCode);
        var liveId = await AddOtpAsync(WrongCode);

        await AssertMessageAsync(await VerifyEmailAsync(secondCode), HttpStatusCode.OK, $"{_email}, Your email is verified.");

        Assert.True(await IsVerifiedAsync());
        Assert.False(await IsUsedAsync(liveId));
    }

    [Fact]
    public async Task VerifyOtp_WithTheRightCode_ReturnsAMessageAndVerifiesTheUser()
    {
        var id = await AddOtpAsync(Code);

        await AssertMessageAsync(await VerifyOtpAsync(_email, Code), HttpStatusCode.OK, "OTP verified successfully.");

        Assert.True(await IsVerifiedAsync());
        Assert.True(await IsUsedAsync(id));
    }

    [Theory]
    [InlineData(WrongCode)]
    [InlineData("")]
    public async Task VerifyOtp_WithAWrongCode_ReturnsAMessageAndChangesNothing(string otp)
    {
        var id = await AddOtpAsync(Code);

        await AssertMessageAsync(await VerifyOtpAsync(_email, otp), HttpStatusCode.BadRequest, InvalidOtpMessage);

        Assert.False(await IsVerifiedAsync());
        Assert.False(await IsUsedAsync(id));
    }

    [Fact]
    public async Task VerifyOtp_ForAnUnknownEmail_LooksTheSameAsAWrongCode()
    {
        await AssertMessageAsync(
            await VerifyOtpAsync("nobody@example.com", Code), HttpStatusCode.BadRequest, InvalidOtpMessage);
    }

    [Fact]
    public async Task VerifyOtp_WhenSomethingUnexpectedFails_HidesTheDetails()
    {
        using var host = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped<IOTPService, BrokenOtpService>()));
        using var client = host.CreateClient();

        var response = await client.PostAsJsonAsync("/api/account/Verify-otp",
            new { email = _email, otp = Code, type = "EMAIL_VERIFICATION" });

        Assert.DoesNotContain(BrokenOtpService.Detail, await response.Content.ReadAsStringAsync());
        await AssertMessageAsync(response, HttpStatusCode.BadRequest, "The OTP could not be verified. Please try again.");
    }

    [Fact]
    public async Task ResendOtp_SendsACodeThatVerifiesTheEmail()
    {
        await AssertMessageAsync(await ResendOtpAsync(_email), HttpStatusCode.OK,
            "An OTP has been sent to your email address.");

        var otp = await QueryAsync(db => db.UserOtps.SingleAsync(o => o.Email == _email));
        var mail = Assert.Single(_factory.Email.Sent);
        Assert.Equal(_email, mail.Email);
        Assert.Contains(otp.Otp, mail.Message);
        Assert.Equal(HttpStatusCode.OK, (await VerifyEmailAsync(otp.Otp)).StatusCode);
    }

    [Fact]
    public async Task ResendOtp_WhenTheEmailIsNotSent_ReturnsAnError()
    {
        _factory.Email.Succeeds = false;

        await AssertMessageAsync(await ResendOtpAsync(_email), HttpStatusCode.InternalServerError,
            "The OTP could not be sent. Please try again later.");
    }

    [Fact]
    public async Task ResendOtp_ForAnUnknownEmail_ReturnsAMessageAndSendsNothing()
    {
        await AssertMessageAsync(await ResendOtpAsync("nobody@example.com"), HttpStatusCode.BadRequest, NotSentMessage);

        Assert.Empty(_factory.Email.Sent);
    }

    [Fact]
    public async Task ResendOtp_WhenSomethingUnexpectedFails_HidesTheDetails()
    {
        _factory.Email.Failure = new FormatException("smtp-secret-detail");

        var response = await ResendOtpAsync(_email);

        Assert.DoesNotContain("smtp-secret-detail", await response.Content.ReadAsStringAsync());
        await AssertMessageAsync(response, HttpStatusCode.BadRequest, NotSentMessage);
    }

    private Task<HttpResponseMessage> VerifyEmailAsync(string otp) =>
        _client.GetAsync($"/api/account/verifyemail?email={Uri.EscapeDataString(_email)}&otp={otp}");

    private Task<HttpResponseMessage> VerifyOtpAsync(string email, string otp) =>
        _client.PostAsJsonAsync("/api/account/Verify-otp", new { email, otp, type = "EMAIL_VERIFICATION" });

    // The Angular client sends an empty otp here.
    private Task<HttpResponseMessage> ResendOtpAsync(string email) =>
        _client.PostAsJsonAsync("/api/account/resend-otp", new { email, otp = "", type = "EMAIL_VERIFICATION" });

    private static async Task AssertMessageAsync(HttpResponseMessage response, HttpStatusCode status, string message)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Object, body.ValueKind);
        Assert.Equal(message, body.GetProperty("message").GetString());
    }

    private async Task<int> AddOtpAsync(string code, OtpType type = OtpType.EMAIL_VERIFICATION, bool isUsed = false,
        int expiresInMinutes = 10, string? email = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var otp = new UserOTP
        {
            Email = email ?? _email,
            Otp = code,
            Type = type,
            IsUsed = isUsed,
            ExpiryDate = DateTime.UtcNow.AddMinutes(expiresInMinutes)
        };
        db.UserOtps.Add(otp);
        await db.SaveChangesAsync();
        return otp.Id;
    }

    private Task<bool> IsVerifiedAsync() =>
        QueryAsync(db => db.Users.Where(u => u.Email == _email).Select(u => u.IsEmailVerified).SingleAsync());

    private Task<bool> IsUsedAsync(int id) =>
        QueryAsync(db => db.UserOtps.Where(o => o.Id == id).Select(o => o.IsUsed).SingleAsync());

    private async Task<T> QueryAsync<T>(Func<MyApplicationDbContext, Task<T>> query)
    {
        using var scope = _factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>());
    }
}
