using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

public class DatabaseSeederTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public DatabaseSeederTests(WebApplicationFactory<Program> factory)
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

    private async Task RunSeederAsync(CapturingLogger<DatabaseSeeder>? logger = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        var seeder = new DatabaseSeeder(db, logger ?? new CapturingLogger<DatabaseSeeder>());
        await seeder.SeedAsync();
    }

    private static async Task AssertRowCountsAsync(IServiceProvider services, int stations, int distances, int settings)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(stations, await db.Stations.CountAsync());
        Assert.Equal(distances, await db.StationDistances.CountAsync());
        Assert.Equal(settings, await db.Settings.CountAsync());
    }

    private async Task AddStationAsync(string name, int order)
    {
        using var setup = _factory.Services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Stations.Add(new Station
        {
            StationName = name,
            StationLocation = "Somewhere",
            Latitude = 23.7,
            Longitude = 90.4,
            StationOrder = order,
            IsActive = true
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task EmptyDatabase_GetsSixteenStationsFifteenDistancesAndOneSettingsRow()
    {
        ResetDatabase();

        await RunSeederAsync();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        Assert.Equal(16, await db.Stations.CountAsync());
        Assert.Equal(15, await db.StationDistances.CountAsync());
        Assert.Equal(1, await db.Settings.CountAsync());

        var settings = await db.Settings.SingleAsync();
        Assert.Equal(5, settings.UnitFare);
        Assert.Equal(20, settings.MinimumFare);

        var uttaraNorth = await db.Stations.SingleAsync(s => s.StationName == "Uttara North");
        Assert.Equal(1, uttaraNorth.StationOrder);
        Assert.Equal("Diabari, Uttara", uttaraNorth.StationLocation);
        Assert.Equal(23.86967, uttaraNorth.Latitude, 5);
        Assert.Equal(90.36763, uttaraNorth.Longitude, 5);
        Assert.True(uttaraNorth.IsActive);
        Assert.False(uttaraNorth.IsDeleted);

        var firstDistance = await db.StationDistances
            .Include(sd => sd.FromStation)
            .Include(sd => sd.ToStation)
            .SingleAsync(sd => sd.FromStation!.StationName == "Uttara North"
                            && sd.ToStation!.StationName == "Uttara Center");
        Assert.Equal(1.17, firstDistance.Distance, 6);
    }

    [Fact]
    public async Task RunningSeederTwice_LeavesCountsUnchanged()
    {
        ResetDatabase();

        await RunSeederAsync();
        var logger = new CapturingLogger<DatabaseSeeder>();
        await RunSeederAsync(logger);

        await AssertRowCountsAsync(_factory.Services, 16, 15, 1);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("already seeded"));
    }

    [Fact]
    public async Task PartiallySeeded_OnlySettingsHasRow_SeedsNothingAndLogsError()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            db.Settings.Add(new Settings { UnitFare = 7, MinimumFare = 30 });
            await db.SaveChangesAsync();
        }
        var logger = new CapturingLogger<DatabaseSeeder>();

        await RunSeederAsync(logger);

        await AssertRowCountsAsync(_factory.Services, 0, 0, 1);
        using var scope = _factory.Services.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>().Settings.SingleAsync();
        Assert.Equal(7, settings.UnitFare);
        Assert.Equal(30, settings.MinimumFare);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task PartiallySeeded_OnlyStationHasRow_SeedsNothingAndLogsError()
    {
        ResetDatabase();
        await AddStationAsync("Pre-existing Station", 1);
        var logger = new CapturingLogger<DatabaseSeeder>();

        await RunSeederAsync(logger);

        await AssertRowCountsAsync(_factory.Services, 1, 0, 0);
        using var scope = _factory.Services.CreateScope();
        var check = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal("Pre-existing Station", (await check.Stations.SingleAsync()).StationName);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task PartiallySeeded_StationsAndDistancesHaveRows_SettingsEmpty_SeedsNothingAndLogsError()
    {
        // StationDistances cannot hold a row without its stations (foreign keys), so the third partial state is
        // "Stations and StationDistances filled, Settings empty".
        ResetDatabase();
        await AddStationAsync("Pre-existing From", 1);
        await AddStationAsync("Pre-existing To", 2);
        using (var setup = _factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            var from = await db.Stations.SingleAsync(s => s.StationName == "Pre-existing From");
            var to = await db.Stations.SingleAsync(s => s.StationName == "Pre-existing To");
            db.StationDistances.Add(new StationDistance
            {
                FromStationId = from.StationId,
                ToStationId = to.StationId,
                Distance = 1.17
            });
            await db.SaveChangesAsync();
        }
        var logger = new CapturingLogger<DatabaseSeeder>();

        await RunSeederAsync(logger);

        await AssertRowCountsAsync(_factory.Services, 2, 1, 0);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task AfterSeeding_FareEndpoint_ReturnsEighteenPointSevenSevenKmFromUttaraNorthToMotijheel()
    {
        ResetDatabase();
        await RunSeederAsync();

        int uttaraNorthId;
        int motijheelId;
        using (var lookup = _factory.Services.CreateScope())
        {
            var db = lookup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            uttaraNorthId = (await db.Stations.SingleAsync(s => s.StationName == "Uttara North")).StationId;
            motijheelId = (await db.Stations.SingleAsync(s => s.StationName == "Motijheel")).StationId;
        }

        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/api/station/fare?fromStationId={uttaraNorthId}&toStationId={motijheelId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var fares = JsonSerializer.Deserialize<List<StationFareDto>>(body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(fares);
        var fare = Assert.Single(fares);
        Assert.Equal(18.77, fare.Distance, 3);
    }

    [Fact]
    public async Task SeedAsync_WhenDatabaseIsMissing_DoesNotThrowAndLogsWarning()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>().Database.EnsureDeleted();
        }
        var logger = new CapturingLogger<DatabaseSeeder>();

        var exception = await Record.ExceptionAsync(() => RunSeederAsync(logger));

        Assert.Null(exception);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task SeedAsync_WhenDistanceInsertFailsAfterStationsAreInserted_RollsBackAllThreeTables()
    {
        // Stations are written before distances (foreign keys), so a CHECK that rejects every distance row makes
        // the failure happen after the stations are already in the transaction.
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>().Database.ExecuteSqlRaw(
                "ALTER TABLE [StationDistances] ADD CONSTRAINT [CK_StationDistances_SeedTest] CHECK (1 = 0)");
        }
        var logger = new CapturingLogger<DatabaseSeeder>();

        var exception = await Record.ExceptionAsync(() => RunSeederAsync(logger));

        Assert.Null(exception);
        await AssertRowCountsAsync(_factory.Services, 0, 0, 0);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task StartupHost_WithEmptyDatabase_RunsSeederAndSeedsAllThreeTables()
    {
        ResetDatabase();

        // A fresh host runs Program.cs again, which is what calls SeedDatabaseAsync at startup.
        using var host = _factory.WithWebHostBuilder(_ => { });
        using var client = host.CreateClient();

        await AssertRowCountsAsync(host.Services, 16, 15, 1);
    }

    [Fact]
    public async Task StartupHost_WithSeedingDisabled_LeavesTablesEmpty()
    {
        ResetDatabase();

        using var host = _factory.WithWebHostBuilder(builder => builder.UseSetting("Seeding:Enabled", "false"));
        using var client = host.CreateClient();

        await AssertRowCountsAsync(host.Services, 0, 0, 0);
    }
}

/// <summary>Keeps log entries in memory so a test can assert on the level and message.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}
