using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

    private async Task RunSeederAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var seeder = scope.ServiceProvider.GetRequiredService<DatabaseSeeder>();
        await seeder.SeedAsync();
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
        await RunSeederAsync();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();

        Assert.Equal(16, await db.Stations.CountAsync());
        Assert.Equal(15, await db.StationDistances.CountAsync());
        Assert.Equal(1, await db.Settings.CountAsync());
    }

    [Fact]
    public async Task PreExistingSettings_IsLeftAsItWas()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            db.Settings.Add(new Settings { UnitFare = 7, MinimumFare = 30 });
            await db.SaveChangesAsync();
        }

        await RunSeederAsync();

        using var scope = _factory.Services.CreateScope();
        var check = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(1, await check.Settings.CountAsync());
        var settings = await check.Settings.SingleAsync();
        Assert.Equal(7, settings.UnitFare);
        Assert.Equal(30, settings.MinimumFare);
        Assert.Equal(16, await check.Stations.CountAsync());
        Assert.Equal(15, await check.StationDistances.CountAsync());
    }

    [Fact]
    public async Task PreExistingSingleStation_KeepsStationsAloneAndSkipsDistances_ButSeedsEmptySettings()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
            db.Stations.Add(new Station
            {
                StationName = "Pre-existing Station",
                StationLocation = "Somewhere",
                Latitude = 23.7,
                Longitude = 90.4,
                StationOrder = 1,
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        await RunSeederAsync();

        using var scope = _factory.Services.CreateScope();
        var check = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(1, await check.Stations.CountAsync());
        Assert.Equal("Pre-existing Station", (await check.Stations.SingleAsync()).StationName);
        Assert.Equal(0, await check.StationDistances.CountAsync());
        Assert.Equal(1, await check.Settings.CountAsync());
        var settings = await check.Settings.SingleAsync();
        Assert.Equal(5, settings.UnitFare);
        Assert.Equal(20, settings.MinimumFare);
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
    public async Task SeedAsync_WhenDatabaseIsMissing_DoesNotThrow()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>().Database.EnsureDeleted();
        }

        var exception = await Record.ExceptionAsync(RunSeederAsync);

        Assert.Null(exception);
    }

    [Fact]
    public async Task SeedAsync_WhenSettingsTableIsMissing_RollsBackStationsAndDistances()
    {
        ResetDatabase();
        using (var setup = _factory.Services.CreateScope())
        {
            setup.ServiceProvider.GetRequiredService<MyApplicationDbContext>()
                .Database.ExecuteSqlRaw("DROP TABLE [Settings]");
        }

        var exception = await Record.ExceptionAsync(RunSeederAsync);

        Assert.Null(exception);
        using var scope = _factory.Services.CreateScope();
        var check = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        Assert.Equal(0, await check.Stations.CountAsync());
        Assert.Equal(0, await check.StationDistances.CountAsync());
    }
}
