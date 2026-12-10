using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Domain.Enums;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

// Replaces Redis at the DI seam so the scanner's cache behaviour runs in-process.
public sealed class ScannerTestFactory : WebApplicationFactory<Program>
{
    public FaultInjectingCache Cache { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDistributedCache>();
            services.AddSingleton<IDistributedCache>(Cache);
        });
    }
}

// An in-memory cache that a test can make fail. IsDown makes every read, write and remove throw,
// as if Redis were unreachable; the prefix properties fail only the keys that start with them.
public sealed class FaultInjectingCache : IDistributedCache
{
    private readonly IDistributedCache _inner = new MemoryDistributedCache(
        Options.Create(new MemoryDistributedCacheOptions()));

    public bool IsDown { get; set; }
    public string? FailReadsWithPrefix { get; set; }
    public string? FailWritesWithPrefix { get; set; }
    public string? FailRemovesWithPrefix { get; set; }

    private void ThrowIfFailing(string key, string? prefix)
    {
        if (IsDown || (prefix is not null && key.StartsWith(prefix, StringComparison.Ordinal)))
            throw new InvalidOperationException("Injected cache failure.");
    }

    public byte[]? Get(string key)
    {
        ThrowIfFailing(key, FailReadsWithPrefix);
        return _inner.Get(key);
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        ThrowIfFailing(key, FailReadsWithPrefix);
        return await _inner.GetAsync(key, token);
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        ThrowIfFailing(key, FailWritesWithPrefix);
        _inner.Set(key, value, options);
    }

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        ThrowIfFailing(key, FailWritesWithPrefix);
        await _inner.SetAsync(key, value, options, token);
    }

    public void Refresh(string key)
    {
        ThrowIfFailing(key, FailReadsWithPrefix);
        _inner.Refresh(key);
    }

    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        ThrowIfFailing(key, FailReadsWithPrefix);
        await _inner.RefreshAsync(key, token);
    }

    public void Remove(string key)
    {
        ThrowIfFailing(key, FailRemovesWithPrefix);
        _inner.Remove(key);
    }

    public async Task RemoveAsync(string key, CancellationToken token = default)
    {
        ThrowIfFailing(key, FailRemovesWithPrefix);
        await _inner.RemoveAsync(key, token);
    }
}

public class ScannerJourneyTests : IClassFixture<ScannerTestFactory>
{
    private const string EntryGate = "Entry";
    private const string ExitGate = "Exit";
    private const string RepeatScanMessage = "Already scanned. Please pass through.";
    private const string AlreadyInsideMessage = "Already inside. Please scan at the exit gate.";
    private const string NoActiveRapidPassMessage = "No active journey found for this rapid pass";
    private const string NoActiveTicketMessage = "No active journey found for this ticket";
    private const string ExitGateTicketMessage = "Scan your Qr ticket in the Exit Gate. Thank you";
    private const string InsufficientBalanceMessage = "Insufficient Balance. Please recharge your wallet. Thank You!";
    private const string InvalidStationMessage = "Invalid station";
    private const string TicketUsedMessage = "This ticket is already been used";
    private const string TicketExpiredMessage = "This ticket is already expire. Use A new ticket";
    private const string TripTimeLimitExceededMessage =
        "You have exceeded the 100-minute travel time limit. Please contact the station office.";
    private const double StartingBalance = 100;
    private const int ConcurrencyRounds = 5;
    private const int UnknownStationId = 999_999;

    // Station orders in the seed data: Uttara North 1, Uttara Center 2, Pallabi 4.
    // The fare Uttara North -> Pallabi is 30 (see WalletPurchaseFareTests). The seeded MinimumFare is 20.
    private const string UttaraNorth = "Uttara North";
    private const string UttaraCenter = "Uttara Center";
    private const string Pallabi = "Pallabi";

    private readonly ScannerTestFactory _factory;

    public ScannerJourneyTests(ScannerTestFactory factory)
    {
        _factory = factory;
    }

    private sealed record ScanResult(HttpStatusCode StatusCode, string Message);

    private async Task ResetAndSeedAsync()
    {
        _factory.Cache.IsDown = false;
        _factory.Cache.FailReadsWithPrefix = null;
        _factory.Cache.FailWritesWithPrefix = null;
        _factory.Cache.FailRemovesWithPrefix = null;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            db.Database.EnsureDeleted();
            db.Database.EnsureCreated();
        }

        using var seedScope = _factory.Services.CreateScope();
        var seedDb = seedScope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        await new DatabaseSeeder(seedDb, new CapturingLogger<DatabaseSeeder>()).SeedAsync();
    }

    private async Task<int> StationIdAsync(string name)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        return (await db.Stations.SingleAsync(s => s.StationName == name)).StationId;
    }

    private async Task<Guid> CreateUserWithWalletAsync(double balance)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Name = "Scanner Journey Test",
            Email = $"scanner-{userId:N}@example.com",
            PhoneNumber = $"+8801{Random.Shared.Next(100000000, 999999999)}",
            HashedPassword = "not-a-real-hash",
            UserRole = UserRole.User,
            IsEmailVerified = true
        });
        db.UserWallets.Add(new UserWallet { UserId = userId.ToString(), Balance = balance });
        await db.SaveChangesAsync();

        return userId;
    }

    private async Task<Guid> CreateRapidPassAsync(Guid userId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var rapidPass = new RapidPass
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ExpiryTime = DateTime.Now.AddYears(1)
        };
        db.RapidPasses.Add(rapidPass);
        await db.SaveChangesAsync();

        return rapidPass.Id;
    }

    private async Task<Guid> CreateSingleJourneyTicketAsync(
        Guid userId,
        TicketStatus status,
        int fromStationId,
        int toStationId,
        int fare)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            FromStationId = fromStationId,
            ToStationId = toStationId,
            Fare = fare,
            TicketType = TicketType.SingleJourney,
            TicketStatus = status,
            ExpiryTime = DateTime.Now.AddDays(1)
        };

        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();

        return ticket.Id;
    }

    private string BuildQrCode(Guid id, TicketType type)
    {
        using var scope = _factory.Services.CreateScope();
        var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionService>();

        var payload = new QrPayload
        {
            TicketId = id.ToString(),
            ExpiryTime = DateTime.Now.AddDays(1),
            QrType = type.ToString()
        };

        return encryption.Encrypt(JsonSerializer.Serialize(payload));
    }

    private async Task<ScanResult> ScanAsync(string qrCode, int stationId, string gate)
    {
        var client = _factory.CreateClient();
        var request = new QrCodeRequest { QrCode = qrCode, StationId = stationId, Gate = gate };

        var response = await client.PostAsync(
            "/api/scanner/qr-data",
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var message = document.RootElement
            .EnumerateObject()
            .Single(p => string.Equals(p.Name, "Message", StringComparison.OrdinalIgnoreCase))
            .Value.GetString() ?? string.Empty;

        return new ScanResult(response.StatusCode, message);
    }

    // The 10-second repeat-scan marker is keyed scan:{id}:{entry|exit}. Tests clear it directly
    // instead of sleeping for ten seconds.
    private async Task ClearRepeatScanMarkerAsync(Guid id, string gate)
    {
        var cache = _factory.Services.GetRequiredService<IDistributedCache>();
        await cache.RemoveAsync($"scan:{id}:{gate}");
    }

    private async Task<(double Balance, int CompleteCount, int InProgressCount)> RapidPassStateAsync(Guid userId, Guid rapidPassId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var wallet = await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString());
        var complete = await db.Journeys.CountAsync(j => j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.Complete);
        var inProgress = await db.Journeys.CountAsync(j => j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.InProgress);
        return (wallet.Balance, complete, inProgress);
    }

    // Sets UpdatedAt as the entry scan did, so a legacy trip can be dated from it.
    private async Task SetTicketUpdatedAtAsync(Guid ticketId, DateTime updatedAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        ticket.UpdatedAt = updatedAt;
        await db.SaveChangesAsync();
    }

    // The open trip an entry scan writes, dated so the exit can be tested against the trip time limit.
    private async Task SeedOpenTicketTripAsync(Guid userId, Guid ticketId, int fromStationId, DateTime startAtUtc)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(new Journey
        {
            UserId = userId,
            TicketType = TicketType.SingleJourney,
            TicketId = ticketId,
            FromStationId = fromStationId,
            ToStationId = fromStationId,
            Fare = 30,
            StartAt = startAtUtc,
            EndAt = null,
            JourneyStatus = JourneyStatus.InProgress
        });
        await db.SaveChangesAsync();
    }

    private async Task SetTicketExpiryTimeAsync(Guid ticketId, DateTime expiryTime)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        ticket.ExpiryTime = expiryTime;
        await db.SaveChangesAsync();
    }

    private async Task SetWalletBalanceAsync(Guid userId, double balance)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var wallet = await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString());
        wallet.Balance = balance;
        await db.SaveChangesAsync();
    }

    // A trip that a concurrent exit has already closed, with the StartAt the legacy key would carry.
    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    private async Task SeedCompleteRapidPassJourneyAsync(
        Guid userId,
        Guid rapidPassId,
        int fromStationId,
        int toStationId,
        DateTime startAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(new Journey
        {
            UserId = userId,
            TicketType = TicketType.RapidPass,
            RapidPassId = rapidPassId,
            FromStationId = fromStationId,
            ToStationId = toStationId,
            Fare = 30,
            StartAt = startAt,
            EndAt = DateTime.UtcNow,
            JourneyStatus = JourneyStatus.Complete
        });
        await db.SaveChangesAsync();
    }

    // Writes the RapidPass open trip as master stored it in Redis: key = the bare pass id, JSON in PascalCase.
    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    private async Task SetLegacyRapidPassEntryAsync(Guid rapidPassId, int stationId, DateTime entryTimeUtc)
    {
        var json = JsonSerializer.Serialize(new { StationId = stationId, EntryTime = entryTimeUtc, Gate = "Entry" });
        await _factory.Cache.SetStringAsync(
            rapidPassId.ToString(),
            json,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1) });
    }

    // ---------------------------------------------------------------- RapidPass

    [Fact]
    public async Task RapidPass_EntryThenEntryAfterMarkerCleared_IsRejectedAsAlreadyInside()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);

        var first = await ScanAsync(qr, uttaraNorth, EntryGate);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        var second = await ScanAsync(qr, uttaraNorth, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(AlreadyInsideMessage, second.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(1, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_EntryThenEntryWithinTenSeconds_IsRejectedAsAlreadyScanned()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);

        var first = await ScanAsync(qr, uttaraNorth, EntryGate);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await ScanAsync(qr, uttaraNorth, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(RepeatScanMessage, second.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(1, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_EntryThenExit_CompletesJourneyDebitsOnce_AndEntryIsAcceptedAgain()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

            var open = await db.Journeys.SingleAsync(j => j.RapidPassId == rapidPassId);
            Assert.Equal(JourneyStatus.InProgress, open.JourneyStatus);
            Assert.Equal(TicketType.RapidPass, open.TicketType);
            Assert.Null(open.TicketId);
            Assert.Equal(uttaraNorth, open.FromStationId);
            Assert.Equal(0, open.Fare);
            Assert.Null(open.EndAt);
        }

        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        var exit = await ScanAsync(qr, pallabi, ExitGate);
        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

            var journey = await db.Journeys.SingleAsync(j => j.RapidPassId == rapidPassId);
            Assert.Equal(TicketType.RapidPass, journey.TicketType);
            Assert.Null(journey.TicketId);
            Assert.Equal(uttaraNorth, journey.FromStationId);
            Assert.Equal(pallabi, journey.ToStationId);
            Assert.Equal(30, journey.Fare);
            Assert.Equal(JourneyStatus.Complete, journey.JourneyStatus);
            Assert.NotNull(journey.EndAt);
            Assert.True(journey.StartAt <= journey.EndAt);

            var wallet = await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString());
            Assert.Equal(StartingBalance - 30, wallet.Balance, 6);
        }

        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        var entryAgain = await ScanAsync(qr, uttaraNorth, EntryGate);
        Assert.Equal(HttpStatusCode.OK, entryAgain.StatusCode);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(1, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_ConcurrentEntries_OneOpensAndOneIsRejectedWithOneOpenTrip()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var rapidPassId = await CreateRapidPassAsync(userId);
            var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);

            var results = await Task.WhenAll(
                ScanAsync(qr, uttaraNorth, EntryGate),
                ScanAsync(qr, uttaraNorth, EntryGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            // The loser is rejected by the open-trip check or the unique index, or by the repeat-scan marker
            // when the winner's marker was already written.
            Assert.True(
                rejected.Message is AlreadyInsideMessage or RepeatScanMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            var state = await RapidPassStateAsync(userId, rapidPassId);
            Assert.Equal(StartingBalance, state.Balance, 6);
            Assert.Equal(0, state.CompleteCount);
            Assert.Equal(1, state.InProgressCount);
        }
    }

    [Fact]
    public async Task RapidPass_ExitSubmittedTwiceAfterMarkerCleared_SecondIsRejectedAndChargedOnce()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "exit");

        var second = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, second.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_ExitSubmittedTwiceWithinTenSeconds_IsRejectedAsAlreadyScannedAndChargedOnce()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);

        var second = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(RepeatScanMessage, second.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
    }

    [Fact]
    public async Task RapidPass_ConcurrentExits_ChargedOnceWithOneCompleteJourney()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var rapidPassId = await CreateRapidPassAsync(userId);
            var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);

            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
            await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

            var results = await Task.WhenAll(
                ScanAsync(qr, pallabi, ExitGate),
                ScanAsync(qr, pallabi, ExitGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            // The loser is rejected by the repeat-scan marker, by the missing open trip, or by the conditional close.
            Assert.True(
                rejected.Message is RepeatScanMessage or NoActiveRapidPassMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            var state = await RapidPassStateAsync(userId, rapidPassId);
            Assert.Equal(StartingBalance - 30, state.Balance, 6);
            Assert.Equal(1, state.CompleteCount);
            Assert.Equal(0, state.InProgressCount);
        }
    }

    [Fact]
    public async Task RapidPass_ExitWithoutEntry_IsRejected()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var pallabi = await StationIdAsync(Pallabi);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_LegacyOpenTripInCacheWithNoRow_ExitMaterializesTheTripAndChargesOnce()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var entryTime = DateTime.UtcNow.AddMinutes(-30);
        await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, entryTime);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

            var journey = await db.Journeys.SingleAsync(j => j.RapidPassId == rapidPassId);
            Assert.Equal(TicketType.RapidPass, journey.TicketType);
            Assert.Null(journey.TicketId);
            Assert.Equal(uttaraNorth, journey.FromStationId);
            Assert.Equal(pallabi, journey.ToStationId);
            Assert.Equal(30, journey.Fare);
            Assert.Equal(JourneyStatus.Complete, journey.JourneyStatus);
            Assert.NotNull(journey.EndAt);
            Assert.True(
                Math.Abs((journey.StartAt - entryTime).TotalSeconds) < 1,
                $"StartAt {journey.StartAt:O} should be the cached entry time {entryTime:O}.");
        }

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
        Assert.Null(await _factory.Cache.GetStringAsync(rapidPassId.ToString()));

        var entryAgain = await ScanAsync(qr, uttaraNorth, EntryGate);
        Assert.Equal(HttpStatusCode.OK, entryAgain.StatusCode);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_LegacyOpenTripConcurrentExits_ChargedOnceWithOneCompleteJourney()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var rapidPassId = await CreateRapidPassAsync(userId);
            var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
            await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, DateTime.UtcNow.AddMinutes(-30));

            var results = await Task.WhenAll(
                ScanAsync(qr, pallabi, ExitGate),
                ScanAsync(qr, pallabi, ExitGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.True(
                rejected.Message is RepeatScanMessage or NoActiveRapidPassMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            var state = await RapidPassStateAsync(userId, rapidPassId);
            Assert.Equal(StartingBalance - 30, state.Balance, 6);
            Assert.Equal(1, state.CompleteCount);
            Assert.Equal(0, state.InProgressCount);
        }
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_LegacyOpenTripButCacheReadFails_IsRejectedAndNothingIsCharged()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, DateTime.UtcNow.AddMinutes(-30));

        _factory.Cache.FailReadsWithPrefix = rapidPassId.ToString();
        ScanResult exit;
        try
        {
            exit = await ScanAsync(qr, pallabi, ExitGate);
        }
        finally
        {
            _factory.Cache.FailReadsWithPrefix = null;
        }

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_LegacyKeyForAnAlreadyClosedTrip_IsNotChargedAgain()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var entryTime = DateTime.UtcNow.AddMinutes(-30);
        await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, entryTime);

        // The same trip was already closed by a concurrent exit that has not removed the key yet.
        using (var seedScope = _factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            seedDb.Journeys.Add(new Journey
            {
                UserId = userId,
                TicketType = TicketType.RapidPass,
                RapidPassId = rapidPassId,
                FromStationId = uttaraNorth,
                ToStationId = pallabi,
                Fare = 30,
                StartAt = entryTime,
                EndAt = DateTime.UtcNow,
                JourneyStatus = JourneyStatus.Complete
            });
            await seedDb.SaveChangesAsync();
        }

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_StaleLegacyKeyWithParallelExits_BothRejectedAndKeyRemoved()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var rapidPassId = await CreateRapidPassAsync(userId);
            var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
            var entryTime = DateTime.UtcNow.AddMinutes(-30);
            await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, entryTime);
            await SeedCompleteRapidPassJourneyAsync(userId, rapidPassId, uttaraNorth, pallabi, entryTime);

            var results = await Task.WhenAll(
                ScanAsync(qr, pallabi, ExitGate),
                ScanAsync(qr, pallabi, ExitGate));

            foreach (var result in results)
            {
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
                Assert.Equal(NoActiveRapidPassMessage, result.Message);
            }

            var state = await RapidPassStateAsync(userId, rapidPassId);
            Assert.Equal(StartingBalance, state.Balance, 6);
            Assert.Equal(1, state.CompleteCount);
            Assert.Equal(0, state.InProgressCount);
            Assert.Null(await _factory.Cache.GetStringAsync(rapidPassId.ToString()));
        }
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Theory]
    [InlineData(10)]           // ten minutes in the future: beyond the one-minute allowance
    [InlineData(-2 * 24 * 60)] // two days old: older than the one-day key lifetime
    public async Task RapidPass_LegacyKeyOutsideTheAcceptedWindow_IsRejectedAndNothingIsCharged(int minutesFromNow)
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, DateTime.UtcNow.AddMinutes(minutesFromNow));

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task RapidPass_LegacyExitWithInsufficientBalance_WritesNothingAndRetryAfterTopUpChargesOnce()
    {
        await ResetAndSeedAsync();
        const double lowBalance = 25; // Passes the entry check (MinimumFare 20), fails the exit fare (30).
        var userId = await CreateUserWithWalletAsync(lowBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        await SetLegacyRapidPassEntryAsync(rapidPassId, uttaraNorth, DateTime.UtcNow.AddMinutes(-30));

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(InsufficientBalanceMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(lowBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
        Assert.NotNull(await _factory.Cache.GetStringAsync(rapidPassId.ToString()));

        await SetWalletBalanceAsync(userId, StartingBalance);

        var retry = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
        Assert.Null(await _factory.Cache.GetStringAsync(rapidPassId.ToString()));
    }

    [Fact]
    public async Task RapidPass_ExitWithInsufficientBalance_IsRejectedAndTripStaysOpen()
    {
        await ResetAndSeedAsync();
        const double lowBalance = 25; // Passes the entry check (MinimumFare 20), fails the exit fare (30).
        var userId = await CreateUserWithWalletAsync(lowBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(InsufficientBalanceMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(lowBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(1, state.InProgressCount);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var open = await db.Journeys.SingleAsync(j => j.RapidPassId == rapidPassId);
        Assert.Null(open.EndAt);
        Assert.Equal(0, open.Fare);
    }

    [Fact]
    public async Task RapidPass_EntryWithUnknownStation_IsRejectedAndNoJourneyIsSaved()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);

        var entry = await ScanAsync(qr, UnknownStationId, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, entry.StatusCode);
        Assert.Equal(InvalidStationMessage, entry.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_ExitWithUnknownStation_IsRejectedAndTripStaysOpen()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        var exit = await ScanAsync(qr, UnknownStationId, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(InvalidStationMessage, exit.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(1, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_EntryWithBalanceBelowMinimumFare_IsRejectedWithInsufficientBalanceAndNoJourney()
    {
        await ResetAndSeedAsync();
        const double belowMinimumFare = 10; // The seeded MinimumFare is 20.
        var userId = await CreateUserWithWalletAsync(belowMinimumFare);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);

        var entry = await ScanAsync(qr, uttaraNorth, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, entry.StatusCode);
        Assert.Equal(InsufficientBalanceMessage, entry.Message);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(belowMinimumFare, state.Balance, 6);
        Assert.Equal(0, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_FailedExitThenEntryRetryWithinTenSeconds_IsProcessed()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        // The failed exit must not leave a repeat-scan marker behind.
        var failed = await ScanAsync(qr, pallabi, ExitGate);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Equal(NoActiveRapidPassMessage, failed.Message);
        Assert.Null(await _factory.Cache.GetStringAsync($"scan:{rapidPassId}:exit"));

        var retry = await ScanAsync(qr, uttaraNorth, EntryGate);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Null(await _factory.Cache.GetStringAsync($"scan:{rapidPassId}:exit"));
    }

    [Fact]
    public async Task RapidPass_ExitRightAfterEntryWithoutClearingEntryMarker_IsProcessed()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        // The entry marker (scan:{id}:entry) is still set; the exit gate uses its own key.
        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);
        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
    }

    [Fact]
    public async Task RapidPass_EntryWhenRepeatMarkerWriteFails_StillOpensGateAndExitWorks()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        // The entry itself is saved; only the 10 s marker written after it fails, so the scan must still pass.
        _factory.Cache.FailWritesWithPrefix = $"scan:{rapidPassId}:entry";
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.FailWritesWithPrefix = null;
        }

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
    }

    [Fact]
    public async Task RapidPass_ExitSavedButRepeatMarkerWriteFails_StillReturnsOkAndNextEntryIsAccepted()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(rapidPassId, "entry");

        // The journey is completed and charged in the database when the exit marker write fails.
        _factory.Cache.FailWritesWithPrefix = $"scan:{rapidPassId}:exit";
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.FailWritesWithPrefix = null;
        }

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(1, state.InProgressCount);
    }

    [Fact]
    public async Task RapidPass_RedisDown_EntryExitAndSecondEntryAreDecidedByTheDatabase()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var qr = BuildQrCode(rapidPassId, TicketType.RapidPass);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        _factory.Cache.IsDown = true;
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraNorth, EntryGate)).StatusCode);

            var secondEntry = await ScanAsync(qr, uttaraNorth, EntryGate);
            Assert.Equal(HttpStatusCode.BadRequest, secondEntry.StatusCode);
            Assert.Equal(AlreadyInsideMessage, secondEntry.Message);

            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.IsDown = false;
        }

        var state = await RapidPassStateAsync(userId, rapidPassId);
        Assert.Equal(StartingBalance - 30, state.Balance, 6);
        Assert.Equal(1, state.CompleteCount);
        Assert.Equal(0, state.InProgressCount);
    }

    // ---------------------------------------------------------------- One-time ticket

    [Fact]
    public async Task SingleJourney_EntryInsideRouteThenExit_OpensThenCompletesJourneyFromActualEntryStation()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var entry = await ScanAsync(qr, uttaraCenter, EntryGate);
        Assert.Equal(HttpStatusCode.OK, entry.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

            var open = await db.Journeys.SingleAsync(j => j.TicketId == ticketId);
            Assert.Equal(JourneyStatus.InProgress, open.JourneyStatus);
            Assert.Equal(TicketType.SingleJourney, open.TicketType);
            Assert.Null(open.RapidPassId);
            Assert.Equal(userId, open.UserId);
            Assert.Equal(uttaraCenter, open.FromStationId);
            Assert.Equal(30, open.Fare);
            Assert.Null(open.EndAt);

            var ticketAfterEntry = await db.Tickets.SingleAsync(t => t.Id == ticketId);
            Assert.Equal(TicketStatus.InUse, ticketAfterEntry.TicketStatus);
        }

        await ClearRepeatScanMarkerAsync(ticketId, "entry");

        var exit = await ScanAsync(qr, pallabi, ExitGate);
        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var journey = await verifyDb.Journeys.SingleAsync(j => j.TicketId == ticketId);
        Assert.Equal(TicketType.SingleJourney, journey.TicketType);
        Assert.Null(journey.RapidPassId);
        Assert.Equal(uttaraCenter, journey.FromStationId);
        Assert.Equal(pallabi, journey.ToStationId);
        Assert.Equal(30, journey.Fare);
        Assert.Equal(JourneyStatus.Complete, journey.JourneyStatus);
        Assert.NotNull(journey.EndAt);
        Assert.True(journey.StartAt <= journey.EndAt);

        var ticket = await verifyDb.Tickets.SingleAsync(t => t.Id == ticketId);
        Assert.Equal(TicketStatus.Used, ticket.TicketStatus);

        var wallet = await verifyDb.UserWallets.SingleAsync(w => w.UserId == userId.ToString());
        Assert.Equal(StartingBalance, wallet.Balance, 6);
    }

    [Fact]
    public async Task SingleJourney_ConcurrentEntries_OneOpensAndOneIsRejectedWithOneJourney()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
            var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

            var results = await Task.WhenAll(
                ScanAsync(qr, uttaraCenter, EntryGate),
                ScanAsync(qr, uttaraCenter, EntryGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.True(
                rejected.Message is ExitGateTicketMessage or RepeatScanMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
            Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        }
    }

    [Fact]
    public async Task SingleJourney_ConcurrentExits_OneCompletesAndTheOtherIsRejectedWithOneJourney()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
            var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);
            await ClearRepeatScanMarkerAsync(ticketId, "entry");

            var results = await Task.WhenAll(
                ScanAsync(qr, pallabi, ExitGate),
                ScanAsync(qr, pallabi, ExitGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            // The loser is rejected by the repeat-scan marker, by the missing open trip, by the conditional
            // close, or by a ticket the winner has already marked Used.
            Assert.True(
                rejected.Message is RepeatScanMessage or NoActiveTicketMessage or TicketUsedMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            Assert.Equal(TicketStatus.Used, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
            Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
            Assert.Equal(0, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.InProgress));
            Assert.Equal(StartingBalance, (await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString())).Balance, 6);
        }
    }

    [Fact]
    public async Task SingleJourney_EntryWhenRepeatMarkerWriteFails_TicketIsInUseAndExitWorks()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        _factory.Cache.FailWritesWithPrefix = $"scan:{ticketId}:entry";
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.FailWritesWithPrefix = null;
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
            Assert.Equal(JourneyStatus.InProgress, (await db.Journeys.SingleAsync(j => j.TicketId == ticketId)).JourneyStatus);
        }

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
    }

    [Fact]
    public async Task SingleJourney_RepeatEntryWithinTenSeconds_IsRejectedAsAlreadyScanned()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);

        var repeat = await ScanAsync(qr, uttaraCenter, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, repeat.StatusCode);
        Assert.Equal(RepeatScanMessage, repeat.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        Assert.Equal(TicketStatus.InUse, ticket.TicketStatus);
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.InProgress));
    }

    [Fact]
    public async Task SingleJourney_RepeatExitWithinTenSeconds_IsRejectedAsAlreadyScanned()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);

        var repeat = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, repeat.StatusCode);
        Assert.Equal(RepeatScanMessage, repeat.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
    }

    [Fact]
    public async Task SingleJourney_FailedScanThenEntryRetryWithinTenSeconds_IsProcessed()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        // A Fresh ticket at the exit gate fails, so it must not set the repeat-scan marker.
        var failed = await ScanAsync(qr, pallabi, ExitGate);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Contains("Entry Gate", failed.Message);

        var retry = await ScanAsync(qr, uttaraCenter, EntryGate);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        Assert.Equal(TicketStatus.InUse, ticket.TicketStatus);
    }

    // ----------------------------------------------- Trips opened before ADR 0004 (materialized at exit)

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task SingleJourney_LegacyInUseTicketWithNoJourney_ExitMaterializesTheTripAndCompletesIt()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
        var updatedAt = DateTime.Now.AddMinutes(-42);
        await SetTicketUpdatedAtAsync(ticketId, updatedAt);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        var journey = await db.Journeys.SingleAsync(j => j.TicketId == ticketId);
        Assert.Equal(TicketType.SingleJourney, journey.TicketType);
        Assert.Null(journey.RapidPassId);
        Assert.Equal(userId, journey.UserId);
        Assert.Equal(uttaraNorth, journey.FromStationId);
        Assert.Equal(pallabi, journey.ToStationId);
        Assert.Equal(30, journey.Fare);
        Assert.Equal(JourneyStatus.Complete, journey.JourneyStatus);
        Assert.NotNull(journey.EndAt);
        Assert.True(
            Math.Abs((journey.StartAt - updatedAt.ToUniversalTime()).TotalSeconds) < 1,
            $"StartAt {journey.StartAt:O} should be the UTC form of UpdatedAt {updatedAt:O}.");

        Assert.Equal(TicketStatus.Used, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(StartingBalance, (await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString())).Balance, 6);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task SingleJourney_LegacyInUseTicketConcurrentExits_OneCompletesAndTheOtherIsRejectedWithOneJourney()
    {
        await ResetAndSeedAsync();
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        for (var round = 0; round < ConcurrencyRounds; round++)
        {
            var userId = await CreateUserWithWalletAsync(StartingBalance);
            var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
            await SetTicketUpdatedAtAsync(ticketId, DateTime.Now.AddMinutes(-42));
            var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

            var results = await Task.WhenAll(
                ScanAsync(qr, pallabi, ExitGate),
                ScanAsync(qr, pallabi, ExitGate));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.True(
                rejected.Message is RepeatScanMessage or NoActiveTicketMessage or TicketUsedMessage,
                $"Round {round}: unexpected message '{rejected.Message}'.");

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
            Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
            Assert.Equal(TicketStatus.Used, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
            Assert.Equal(StartingBalance, (await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString())).Balance, 6);
        }
    }

    [Fact]
    public async Task SingleJourney_InUseTicketThatAlreadyHasACompleteJourney_IsRejectedAndNoSecondJourneyIsWritten()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
        using (var seedScope = _factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            seedDb.Journeys.Add(NewJourney(userId, TicketType.SingleJourney, uttaraNorth, pallabi, ticketId: ticketId));
            await seedDb.SaveChangesAsync();
        }
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(NoActiveTicketMessage, exit.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
        Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(StartingBalance, (await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString())).Balance, 6);
    }

    [Fact]
    public async Task SingleJourney_ExitMoreThan100MinutesAfterEntry_IsRejectedAndTripStaysOpen()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
        await SeedOpenTicketTripAsync(userId, ticketId, uttaraNorth, DateTime.UtcNow.AddMinutes(-101));
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(TripTimeLimitExceededMessage, exit.Message);

        // A rejected exit sets no repeat-scan marker: scanning again gives the same answer, not "Already scanned".
        var retry = await ScanAsync(qr, pallabi, ExitGate);
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        Assert.Equal(TripTimeLimitExceededMessage, retry.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        var journey = await db.Journeys.SingleAsync(j => j.TicketId == ticketId);
        Assert.Equal(JourneyStatus.InProgress, journey.JourneyStatus);
        Assert.Equal(uttaraNorth, journey.ToStationId);
        Assert.Null(journey.EndAt);
        Assert.Equal(StartingBalance, (await db.UserWallets.SingleAsync(w => w.UserId == userId.ToString())).Balance, 6);
    }

    // TEMP (#56 transition): remove with the transition fallback (ADR 0004)
    [Fact]
    public async Task SingleJourney_LegacyInUseTicketOlderThan100Minutes_ExitIsRejectedAndNoJourneyIsWritten()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
        await SetTicketUpdatedAtAsync(ticketId, DateTime.Now.AddMinutes(-101));
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(TripTimeLimitExceededMessage, exit.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(0, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
    }

    // Entry is now the only place the ticket's ExpiryTime is checked.
    [Fact]
    public async Task SingleJourney_EntryWithExpiredFreshTicket_IsRejectedAndNoJourneyIsWritten()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        await SetTicketExpiryTimeAsync(ticketId, DateTime.Now.AddMinutes(-1));
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var entry = await ScanAsync(qr, uttaraNorth, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, entry.StatusCode);
        Assert.Equal(TicketExpiredMessage, entry.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.Fresh, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(0, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
    }

    // The ticket's ExpiryTime is checked at entry only; once inside, the 100-minute trip limit decides the exit.
    [Fact]
    public async Task SingleJourney_ExitWithin100MinutesAfterTheTicketExpiredInside_IsAccepted()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.InUse, uttaraNorth, pallabi, fare: 30);
        await SetTicketExpiryTimeAsync(ticketId, DateTime.Now.AddMinutes(-30));
        await SeedOpenTicketTripAsync(userId, ticketId, uttaraNorth, DateTime.UtcNow.AddMinutes(-99));
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var exit = await ScanAsync(qr, pallabi, ExitGate);

        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.Used, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        var journey = await db.Journeys.SingleAsync(j => j.TicketId == ticketId);
        Assert.Equal(JourneyStatus.Complete, journey.JourneyStatus);
        Assert.Equal(pallabi, journey.ToStationId);
    }

    [Fact]
    public async Task SingleJourney_EntryWithUnknownStation_IsRejectedAndTicketStaysFresh()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        var entry = await ScanAsync(qr, UnknownStationId, EntryGate);

        Assert.Equal(HttpStatusCode.BadRequest, entry.StatusCode);
        Assert.Equal(InvalidStationMessage, entry.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.Fresh, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(0, await db.Journeys.CountAsync(j => j.TicketId == ticketId));
    }

    [Fact]
    public async Task SingleJourney_ExitWithUnknownStation_IsRejectedAndTicketStaysInUse()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);
        await ClearRepeatScanMarkerAsync(ticketId, "entry");

        var exit = await ScanAsync(qr, UnknownStationId, ExitGate);

        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(InvalidStationMessage, exit.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.InUse, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.InProgress));
        Assert.Equal(0, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
    }

    [Fact]
    public async Task SingleJourney_ExitSavedButRepeatMarkerWriteFails_StillReturnsOk()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);

        _factory.Cache.FailWritesWithPrefix = $"scan:{ticketId}:exit";
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.FailWritesWithPrefix = null;
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        Assert.Equal(TicketStatus.Used, ticket.TicketStatus);
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
    }

    [Fact]
    public async Task SingleJourney_RedisDown_EntryAndExitStillWork()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var uttaraCenter = await StationIdAsync(UttaraCenter);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Fresh, uttaraNorth, pallabi, fare: 30);
        var qr = BuildQrCode(ticketId, TicketType.SingleJourney);

        _factory.Cache.IsDown = true;
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, uttaraCenter, EntryGate)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await ScanAsync(qr, pallabi, ExitGate)).StatusCode);
        }
        finally
        {
            _factory.Cache.IsDown = false;
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(TicketStatus.Used, (await db.Tickets.SingleAsync(t => t.Id == ticketId)).TicketStatus);
        Assert.Equal(1, await db.Journeys.CountAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.Complete));
    }

    // ---------------------------------------------------------------- Schema

    [Fact]
    public async Task Journey_SingleJourneyWithOnlyTicketId_IsSaved()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Used, uttaraNorth, pallabi, fare: 30);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(NewJourney(userId, TicketType.SingleJourney, uttaraNorth, pallabi, ticketId: ticketId));

        await db.SaveChangesAsync();

        var saved = await db.Journeys.SingleAsync(j => j.TicketId == ticketId);
        Assert.Null(saved.RapidPassId);
    }

    [Theory]
    [InlineData(TicketType.SingleJourney, true, true)]
    [InlineData(TicketType.SingleJourney, false, false)]
    [InlineData(TicketType.SingleJourney, true, false)]
    [InlineData(TicketType.RapidPass, false, true)]
    [InlineData(TicketType.RapidPass, true, true)]
    [InlineData(TicketType.RapidPass, false, false)]
    public async Task Journey_TicketTypeWithWrongLinks_ViolatesCheckConstraint(
        TicketType ticketType, bool linkRapidPass, bool linkTicket)
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Used, uttaraNorth, pallabi, fare: 30);
        var rapidPassId = await CreateRapidPassAsync(userId);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(NewJourney(
            userId,
            ticketType,
            uttaraNorth,
            pallabi,
            ticketId: linkTicket ? ticketId : null,
            rapidPassId: linkRapidPass ? rapidPassId : null));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Contains("CK_Journeys_TicketType_Id", exception.InnerException?.Message ?? exception.Message);
    }

    [Fact]
    public async Task Journey_TwoJourneysForSameSingleJourneyTicket_ViolatesUniqueIndex()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);
        var ticketId = await CreateSingleJourneyTicketAsync(userId, TicketStatus.Used, uttaraNorth, pallabi, fare: 30);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(NewJourney(userId, TicketType.SingleJourney, uttaraNorth, pallabi, ticketId: ticketId));
        db.Journeys.Add(NewJourney(userId, TicketType.SingleJourney, uttaraNorth, pallabi, ticketId: ticketId));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Contains("IX_Journeys_TicketId", exception.InnerException?.Message ?? exception.Message);
    }

    [Fact]
    public async Task Journey_TwoInProgressJourneysForSameRapidPass_ViolatesOpenIndex()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(NewJourney(userId, TicketType.RapidPass, uttaraNorth, pallabi, rapidPassId: rapidPassId, status: JourneyStatus.InProgress));
        db.Journeys.Add(NewJourney(userId, TicketType.RapidPass, uttaraNorth, pallabi, rapidPassId: rapidPassId, status: JourneyStatus.InProgress));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Contains("IX_Journeys_RapidPassId_Open", exception.InnerException?.Message ?? exception.Message);
    }

    [Fact]
    public async Task Journey_TwoCompleteJourneysForSameRapidPass_AreBothSaved()
    {
        await ResetAndSeedAsync();
        var userId = await CreateUserWithWalletAsync(StartingBalance);
        var rapidPassId = await CreateRapidPassAsync(userId);
        var uttaraNorth = await StationIdAsync(UttaraNorth);
        var pallabi = await StationIdAsync(Pallabi);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Journeys.Add(NewJourney(userId, TicketType.RapidPass, uttaraNorth, pallabi, rapidPassId: rapidPassId));
        db.Journeys.Add(NewJourney(userId, TicketType.RapidPass, uttaraNorth, pallabi, rapidPassId: rapidPassId));

        await db.SaveChangesAsync();

        Assert.Equal(2, await db.Journeys.CountAsync(j => j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.Complete));
    }

    private static Journey NewJourney(
        Guid userId,
        TicketType ticketType,
        int fromStationId,
        int toStationId,
        Guid? ticketId = null,
        Guid? rapidPassId = null,
        JourneyStatus status = JourneyStatus.Complete)
    {
        var now = DateTime.UtcNow;
        return new Journey
        {
            UserId = userId,
            TicketType = ticketType,
            TicketId = ticketId,
            RapidPassId = rapidPassId,
            FromStationId = fromStationId,
            ToStationId = toStationId,
            Fare = 30,
            StartAt = now.AddMinutes(-5),
            EndAt = status == JourneyStatus.Complete ? now : null,
            JourneyStatus = status
        };
    }
}
