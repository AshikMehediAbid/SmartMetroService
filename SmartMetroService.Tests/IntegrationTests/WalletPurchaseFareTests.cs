using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Domain.Enums;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

public class WalletPurchaseFareTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public WalletPurchaseFareTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private void ResetDatabase()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
    }

    private async Task RunSeederAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        await new DatabaseSeeder(db, new CapturingLogger<DatabaseSeeder>()).SeedAsync();
    }

    private async Task<(Guid UserId, string Email)> CreateUserWithWalletAsync(double balance)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var userId = Guid.NewGuid();
        var email = $"fare-{userId:N}@example.com";
        db.Users.Add(new User
        {
            Id = userId,
            Name = "Wallet Fare Test",
            Email = email,
            PhoneNumber = $"+8801{Random.Shared.Next(100000000, 999999999)}",
            HashedPassword = "not-a-real-hash",
            UserRole = UserRole.User,
            IsEmailVerified = true
        });
        db.UserWallets.Add(new UserWallet { UserId = userId.ToString(), Balance = balance });
        await db.SaveChangesAsync();

        return (userId, email);
    }

    private string GenerateJwtToken(Guid userId, string email)
    {
        var config = _factory.Services.GetRequiredService<IConfiguration>();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(ClaimTypes.Name, "Wallet Fare Test"),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, "User")
        };

        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"],
            audience: config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(3),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task AccountBalancePurchase_ChargesServerSideFare_NotClientAmount()
    {
        // Uttara North -> Pallabi is 4.76 km: 23.8 taka, which rounds up to 30. The old nearest-10 rounding gave 20.
        ResetDatabase();
        await RunSeederAsync();

        int fromStationId;
        int toStationId;
        using (var lookup = _factory.Services.CreateScope())
        {
            var db = lookup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            fromStationId = (await db.Stations.SingleAsync(s => s.StationName == "Uttara North")).StationId;
            toStationId = (await db.Stations.SingleAsync(s => s.StationName == "Pallabi")).StationId;
        }

        var (userId, email) = await CreateUserWithWalletAsync(balance: 100);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", GenerateJwtToken(userId, email));

        var request = new PurchaseTicketRequestDto
        {
            FromStationId = fromStationId,
            ToStationId = toStationId,
            UserEmail = email,
            Amount = 1,
            PaymentMethod = PaymentMethod.AccountBalance,
            PaymentFor = PaymentFor.SingleJourney
        };

        var response = await client.PostAsync("/api/payment",
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var check = _factory.Services.CreateScope();
        var checkDb = check.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var ticket = await checkDb.Tickets.SingleAsync(t => t.UserId == userId);
        Assert.Equal(30, ticket.Fare);
        Assert.Equal(TicketType.SingleJourney, ticket.TicketType);
        Assert.Equal(fromStationId, ticket.FromStationId);
        Assert.Equal(toStationId, ticket.ToStationId);

        var wallet = await checkDb.UserWallets.SingleAsync(w => w.UserId == userId.ToString());
        Assert.Equal(70d, wallet.Balance, 6);
    }
}
