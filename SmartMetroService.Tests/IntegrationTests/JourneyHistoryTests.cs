using System.Globalization;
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
using SmartMetroService.Domain.Entities;
using SmartMetroService.Domain.Enums;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

public class JourneyHistoryTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const int MissingJourneyId = 999_999_999;
    private const string JourneyNotFoundMessage = "Journey not found.";

    private readonly WebApplicationFactory<Program> _factory;

    // xUnit makes a new instance per test, so these hold the stations of the current test only.
    private TestStations _stations = null!;

    private sealed record TestStations(int FromId, int ToId, int CenterId, string FromName, string ToName, string CenterName);

    public JourneyHistoryTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    // Other test classes delete and reseed the same database, so each test makes its own stations
    // rather than relying on the seed data (AGENTS.md §6).
    private async Task ArrangeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Database.EnsureCreated();

        var tag = Guid.NewGuid().ToString("N")[..8];
        var from = NewStation(db, $"Journey From {tag}", 1);
        var to = NewStation(db, $"Journey To {tag}", 2);
        var center = NewStation(db, $"Journey Center {tag}", 3);
        await db.SaveChangesAsync();

        _stations = new TestStations(from.StationId, to.StationId, center.StationId,
            from.StationName, to.StationName, center.StationName);
    }

    private static Station NewStation(MyApplicationDbContext db, string name, int order)
    {
        var station = new Station
        {
            StationName = name,
            StationLocation = "Test",
            Latitude = 23.8,
            Longitude = 90.4,
            StationOrder = order,
            IsActive = true
        };
        db.Stations.Add(station);
        return station;
    }

    private async Task<(Guid UserId, string Email)> CreateUserAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var userId = Guid.NewGuid();
        var email = $"journey-{userId:N}@example.com";
        db.Users.Add(new User
        {
            Id = userId,
            Name = "Journey History Test",
            Email = email,
            PhoneNumber = $"+8801{Random.Shared.Next(100000000, 999999999)}",
            HashedPassword = "not-a-real-hash",
            UserRole = UserRole.User,
            IsEmailVerified = true
        });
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
            new Claim(ClaimTypes.Name, "Journey History Test"),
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

    private HttpClient ClientFor(Guid userId, string email)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", GenerateJwtToken(userId, email));
        return client;
    }

    // One journey per call. SingleJourney rows get their own Ticket; RapidPass rows get their own RapidPass.
    private async Task<int> AddJourneyAsync(
        Guid userId,
        TicketType ticketType,
        DateTime startAt,
        DateTime? endAt = null,
        JourneyStatus status = JourneyStatus.Complete,
        int fare = 30,
        int? toStationId = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var fromId = _stations.FromId;
        var toId = toStationId ?? _stations.ToId;

        var journey = new Journey
        {
            UserId = userId,
            TicketType = ticketType,
            FromStationId = fromId,
            ToStationId = toId,
            Fare = fare,
            StartAt = startAt,
            EndAt = endAt,
            JourneyStatus = status
        };

        if (ticketType == TicketType.SingleJourney)
        {
            var ticket = new Ticket
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                FromStationId = fromId,
                ToStationId = toId,
                Fare = fare,
                TicketType = TicketType.SingleJourney,
                TicketStatus = TicketStatus.Used,
                ExpiryTime = startAt.AddDays(2)
            };
            db.Tickets.Add(ticket);
            journey.TicketId = ticket.Id;
        }
        else
        {
            var rapidPass = new RapidPass
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ExpiryTime = startAt.AddDays(1)
            };
            db.RapidPasses.Add(rapidPass);
            journey.RapidPassId = rapidPass.Id;
        }

        db.Journeys.Add(journey);
        await db.SaveChangesAsync();

        return journey.Id;
    }

    // Many completed RapidPass trips on one shared pass (only InProgress rows are unique per pass).
    private async Task AddRapidPassJourneysAsync(Guid userId, int count, DateTime firstStartAt, TimeSpan step)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var fromId = _stations.FromId;
        var toId = _stations.ToId;

        var rapidPass = new RapidPass { Id = Guid.NewGuid(), UserId = userId, ExpiryTime = firstStartAt.AddDays(1) };
        db.RapidPasses.Add(rapidPass);

        for (var i = 0; i < count; i++)
        {
            var startAt = firstStartAt + step * i;
            db.Journeys.Add(new Journey
            {
                UserId = userId,
                TicketType = TicketType.RapidPass,
                RapidPassId = rapidPass.Id,
                FromStationId = fromId,
                ToStationId = toId,
                Fare = 30,
                StartAt = startAt,
                EndAt = startAt.AddMinutes(10),
                JourneyStatus = JourneyStatus.Complete
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetRawAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    // Returns the "data" element of a 200 response.
    private static async Task<JsonElement> GetOkDataAsync(HttpClient client, string url)
    {
        var (status, body) = await GetRawAsync(client, url);
        Assert.True(HttpStatusCode.OK == status, $"GET {url} returned {(int)status}: {body}");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("data").Clone();
    }

    private static List<int> ItemIds(JsonElement listData)
    {
        return listData.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt32()).ToList();
    }

    private static DateTime ParseUtc(string isoString)
    {
        return DateTimeOffset.Parse(isoString, CultureInfo.InvariantCulture).UtcDateTime;
    }

    [Fact]
    public async Task ListJourneys_WithoutToken_Returns401()
    {
        await ArrangeAsync();

        var (status, _) = await GetRawAsync(_factory.CreateClient(), "/api/journeys");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task GetJourney_WithoutToken_Returns401()
    {
        await ArrangeAsync();

        var (status, _) = await GetRawAsync(_factory.CreateClient(), $"/api/journeys/{MissingJourneyId}");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task ListJourneys_TokenForAnUnknownUser_Returns401()
    {
        await ArrangeAsync();
        var ghostId = Guid.NewGuid();
        var client = ClientFor(ghostId, $"ghost-{ghostId:N}@example.com");

        var (status, _) = await GetRawAsync(client, "/api/journeys");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task GetJourney_OfAnotherUser_Returns404WithTheSameBodyAsAMissingJourney()
    {
        await ArrangeAsync();
        var (ownerId, ownerEmail) = await CreateUserAsync();
        var (otherId, otherEmail) = await CreateUserAsync();
        var ownersJourneyId = await AddJourneyAsync(ownerId, TicketType.SingleJourney, new DateTime(2026, 3, 1, 4, 0, 0, DateTimeKind.Utc));

        var otherClient = ClientFor(otherId, otherEmail);
        var (foreignStatus, foreignBody) = await GetRawAsync(otherClient, $"/api/journeys/{ownersJourneyId}");
        var (missingStatus, missingBody) = await GetRawAsync(otherClient, $"/api/journeys/{MissingJourneyId}");

        Assert.Equal(HttpStatusCode.NotFound, foreignStatus);
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);
        Assert.Equal(missingBody, foreignBody);
        using var doc = JsonDocument.Parse(foreignBody);
        Assert.Equal(JourneyNotFoundMessage, doc.RootElement.GetProperty("message").GetString());

        // The owner can still read it, so the 404 is about ownership, not a broken route.
        var ownerData = await GetOkDataAsync(ClientFor(ownerId, ownerEmail), $"/api/journeys/{ownersJourneyId}");
        Assert.Equal(ownersJourneyId, ownerData.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task ListJourneys_ReturnsOnlyTheCallersJourneys_AndCountsOnlyThem()
    {
        await ArrangeAsync();
        var (userA, emailA) = await CreateUserAsync();
        var (userB, _) = await CreateUserAsync();
        var baseTime = new DateTime(2026, 3, 1, 4, 0, 0, DateTimeKind.Utc);

        var a1 = await AddJourneyAsync(userA, TicketType.SingleJourney, baseTime);
        var a2 = await AddJourneyAsync(userA, TicketType.RapidPass, baseTime.AddHours(1));
        await AddJourneyAsync(userB, TicketType.SingleJourney, baseTime.AddHours(2));
        await AddJourneyAsync(userB, TicketType.SingleJourney, baseTime.AddHours(3));

        var data = await GetOkDataAsync(ClientFor(userA, emailA), "/api/journeys");

        Assert.Equal(2, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { a2, a1 }, ItemIds(data));
    }

    [Fact]
    public async Task ListJourneys_WithNoHistory_ReturnsAnEmptyPage()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();

        var data = await GetOkDataAsync(ClientFor(userId, email), "/api/journeys");

        Assert.Empty(data.GetProperty("items").EnumerateArray());
        Assert.Equal(0, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, data.GetProperty("page").GetInt32());
        Assert.Equal(20, data.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task ListJourneys_SingleJourneyItem_HasTheDocumentedShape()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var startAt = new DateTime(2026, 3, 1, 4, 30, 15, 123, DateTimeKind.Utc);
        var endAt = new DateTime(2026, 3, 1, 5, 2, 45, 456, DateTimeKind.Utc);
        var journeyId = await AddJourneyAsync(userId, TicketType.SingleJourney, startAt, endAt, JourneyStatus.Complete, 30);

        var data = await GetOkDataAsync(ClientFor(userId, email), "/api/journeys");

        var item = data.GetProperty("items")[0];
        Assert.Equal(journeyId, item.GetProperty("id").GetInt32());
        Assert.Equal("SingleJourney", item.GetProperty("ticketType").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("rapidPassId").ValueKind);
        Assert.Equal(JsonValueKind.String, item.GetProperty("ticketId").ValueKind);
        Assert.Equal(_stations.FromName, item.GetProperty("fromStationName").GetString());
        Assert.Equal(_stations.ToName, item.GetProperty("toStationName").GetString());
        Assert.Equal(30, item.GetProperty("fare").GetInt32());
        Assert.Equal("Complete", item.GetProperty("status").GetString());

        var startAtText = item.GetProperty("startAt").GetString()!;
        var endAtText = item.GetProperty("endAt").GetString()!;
        Assert.EndsWith("Z", startAtText);
        Assert.EndsWith("Z", endAtText);
        Assert.Equal(startAt, ParseUtc(startAtText));
        Assert.Equal(endAt, ParseUtc(endAtText));
    }

    [Fact]
    public async Task GetJourney_InProgressRapidPassTrip_HasNullEndAtAndRapidPassId()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var startAt = new DateTime(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);
        // Stored as the entry station with fare 0; the API shows the stored values as they are.
        var journeyId = await AddJourneyAsync(userId, TicketType.RapidPass, startAt, null, JourneyStatus.InProgress,
            0, _stations.CenterId);

        var item = await GetOkDataAsync(ClientFor(userId, email), $"/api/journeys/{journeyId}");

        Assert.Equal(journeyId, item.GetProperty("id").GetInt32());
        Assert.Equal("RapidPass", item.GetProperty("ticketType").GetString());
        Assert.Equal(JsonValueKind.String, item.GetProperty("rapidPassId").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("ticketId").ValueKind);
        Assert.Equal(_stations.FromName, item.GetProperty("fromStationName").GetString());
        Assert.Equal(_stations.CenterName, item.GetProperty("toStationName").GetString());
        Assert.Equal(0, item.GetProperty("fare").GetInt32());
        Assert.Equal("InProgress", item.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("endAt").ValueKind);
        Assert.Equal(startAt, ParseUtc(item.GetProperty("startAt").GetString()!));
    }

    [Fact]
    public async Task ListJourneys_OrdersNewestFirst_WithIdDescendingAsTieBreak()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();

        var earliest = await AddJourneyAsync(userId, TicketType.SingleJourney, new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc));
        var tieLow = await AddJourneyAsync(userId, TicketType.SingleJourney, new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc));
        var tieHigh = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc));
        var latest = await AddJourneyAsync(userId, TicketType.SingleJourney, new DateTime(2026, 3, 3, 8, 0, 0, DateTimeKind.Utc));

        var data = await GetOkDataAsync(ClientFor(userId, email), "/api/journeys");

        Assert.True(tieLow < tieHigh, "Insertion order must give ascending ids for this test to mean anything.");
        Assert.Equal(new[] { latest, tieHigh, tieLow, earliest }, ItemIds(data));
    }

    [Fact]
    public async Task ListJourneys_DefaultsToPage1AndPageSize20()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var firstStart = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await AddRapidPassJourneysAsync(userId, 25, firstStart, TimeSpan.FromHours(1));

        var data = await GetOkDataAsync(ClientFor(userId, email), "/api/journeys");

        Assert.Equal(1, data.GetProperty("page").GetInt32());
        Assert.Equal(20, data.GetProperty("pageSize").GetInt32());
        Assert.Equal(25, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(20, data.GetProperty("items").GetArrayLength());
        // Newest first: the first item is the last inserted trip (firstStart + 24 h).
        Assert.Equal(firstStart.AddHours(24), ParseUtc(data.GetProperty("items")[0].GetProperty("startAt").GetString()!));
    }

    [Fact]
    public async Task ListJourneys_SecondPage_ReturnsTheRemainingOldestTrips()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var firstStart = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await AddRapidPassJourneysAsync(userId, 25, firstStart, TimeSpan.FromHours(1));
        var client = ClientFor(userId, email);

        var page2 = await GetOkDataAsync(client, "/api/journeys?page=2&pageSize=20");
        var page3 = await GetOkDataAsync(client, "/api/journeys?page=3&pageSize=20");

        Assert.Equal(2, page2.GetProperty("page").GetInt32());
        Assert.Equal(25, page2.GetProperty("totalCount").GetInt32());
        var page2Items = page2.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(5, page2Items.Count);
        Assert.Equal(firstStart, ParseUtc(page2Items[4].GetProperty("startAt").GetString()!));
        Assert.Equal(firstStart.AddHours(4), ParseUtc(page2Items[0].GetProperty("startAt").GetString()!));
        Assert.Empty(page3.GetProperty("items").EnumerateArray());
        Assert.Equal(25, page3.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task ListJourneys_PageSize100_IsAccepted()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        await AddRapidPassJourneysAsync(userId, 25, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromHours(1));

        var data = await GetOkDataAsync(ClientFor(userId, email), "/api/journeys?pageSize=100");

        Assert.Equal(100, data.GetProperty("pageSize").GetInt32());
        Assert.Equal(25, data.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    public async Task ListJourneys_PageOrPageSizeOutOfRange_Returns400(string query)
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();

        var (status, _) = await GetRawAsync(ClientFor(userId, email), $"/api/journeys?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData("ticketType=Foo")]
    [InlineData("from=notadate")]
    public async Task ListJourneys_UnparseableFilter_Returns400(string query)
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();

        var (status, _) = await GetRawAsync(ClientFor(userId, email), $"/api/journeys?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task ListJourneys_FilterByTicketType_ReturnsOnlyThatType()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var baseTime = new DateTime(2026, 3, 1, 4, 0, 0, DateTimeKind.Utc);
        var single = await AddJourneyAsync(userId, TicketType.SingleJourney, baseTime);
        var pass1 = await AddJourneyAsync(userId, TicketType.RapidPass, baseTime.AddHours(1));
        var pass2 = await AddJourneyAsync(userId, TicketType.RapidPass, baseTime.AddHours(2));
        var client = ClientFor(userId, email);

        var rapidPassOnly = await GetOkDataAsync(client, "/api/journeys?ticketType=RapidPass");
        var singleOnly = await GetOkDataAsync(client, "/api/journeys?ticketType=SingleJourney");

        Assert.Equal(new[] { pass2, pass1 }, ItemIds(rapidPassOnly));
        Assert.Equal(2, rapidPassOnly.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { single }, ItemIds(singleOnly));
        Assert.Equal(1, singleOnly.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task ListJourneys_FromIsInclusive_AndToIsExclusive()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var atFrom = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc));
        var inside = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
        var atTo = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 11, 0, 0, 0, DateTimeKind.Utc));

        var data = await GetOkDataAsync(ClientFor(userId, email),
            "/api/journeys?from=2026-03-10T00:00:00Z&to=2026-03-11T00:00:00Z");

        Assert.Equal(new[] { inside, atFrom }, ItemIds(data));
        Assert.DoesNotContain(atTo, ItemIds(data));
        Assert.Equal(2, data.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task ListJourneys_BoundsWithAnOffset_AreConvertedToUtc()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var atFrom = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc));
        var inside = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
        var atTo = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 11, 0, 0, 0, DateTimeKind.Utc));

        // 06:00 at +06:00 is 00:00 UTC, so the window is the same as the UTC one above.
        var data = await GetOkDataAsync(ClientFor(userId, email),
            "/api/journeys?from=2026-03-10T06:00:00%2B06:00&to=2026-03-11T06:00:00%2B06:00");

        Assert.Equal(new[] { inside, atFrom }, ItemIds(data));
        Assert.DoesNotContain(atTo, ItemIds(data));
    }

    [Fact]
    public async Task ListJourneys_BoundsWithoutAnOffset_AreTreatedAsUtc()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();
        var atFrom = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc));
        var inside = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
        var atTo = await AddJourneyAsync(userId, TicketType.RapidPass, new DateTime(2026, 3, 11, 0, 0, 0, DateTimeKind.Utc));

        var data = await GetOkDataAsync(ClientFor(userId, email),
            "/api/journeys?from=2026-03-10T00:00:00&to=2026-03-11T00:00:00");

        Assert.Equal(new[] { inside, atFrom }, ItemIds(data));
        Assert.DoesNotContain(atTo, ItemIds(data));
    }

    [Fact]
    public async Task ListJourneys_FromAfterTo_Returns400()
    {
        await ArrangeAsync();
        var (userId, email) = await CreateUserAsync();

        var (status, _) = await GetRawAsync(ClientFor(userId, email),
            "/api/journeys?from=2026-03-11T00:00:00Z&to=2026-03-10T00:00:00Z");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}
