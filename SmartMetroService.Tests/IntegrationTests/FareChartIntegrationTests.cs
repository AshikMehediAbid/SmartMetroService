using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartMetroService.Application.Models;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

public class FareChartIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly string[] StationNames =
    {
        "Uttara North", "Uttara Center", "Uttara South", "Pallabi", "Mirpur 11", "Mirpur 10", "Kazipara",
        "Shewrapara", "Agargaon", "Bijoy Sarani", "Farmgate", "Karwan Bazar", "Shahbag", "Dhaka University",
        "Bangladesh Secretariat", "Motijheel"
    };

    // Official fare chart (source of truth). Row i lists the fares from station i+1 to stations i+2..16.
    private static readonly int[][] OfficialChart =
    {
        new[] { 20, 20, 30, 30, 40, 40, 50, 60, 60, 70, 80, 80, 90, 90, 100 },
        new[] { 20, 20, 30, 30, 40, 40, 50, 60, 60, 70, 80, 80, 90, 90 },
        new[] { 20, 20, 30, 30, 40, 40, 50, 60, 60, 70, 70, 80, 90 },
        new[] { 20, 20, 20, 30, 30, 40, 50, 50, 60, 60, 70, 80 },
        new[] { 20, 20, 20, 30, 40, 40, 50, 60, 60, 70, 70 },
        new[] { 20, 20, 20, 30, 30, 40, 50, 50, 60, 60 },
        new[] { 20, 20, 20, 30, 40, 40, 50, 50, 60 },
        new[] { 20, 20, 20, 30, 40, 40, 50, 50 },
        new[] { 20, 20, 20, 30, 30, 40, 50 },
        new[] { 20, 20, 20, 30, 40, 40 },
        new[] { 20, 20, 20, 30, 30 },
        new[] { 20, 20, 20, 30 },
        new[] { 20, 20, 20 },
        new[] { 20, 20 },
        new[] { 20 },
    };

    private readonly WebApplicationFactory<Program> _factory;

    public FareChartIntegrationTests(WebApplicationFactory<Program> factory)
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
        var seeder = new DatabaseSeeder(db, new CapturingLogger<DatabaseSeeder>());
        await seeder.SeedAsync();
    }

    private async Task<Dictionary<string, int>> LoadStationIdsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        return await db.Stations.ToDictionaryAsync(s => s.StationName, s => s.StationId);
    }

    private static Dictionary<(string From, string To), int> BuildExpectedFares()
    {
        var expected = new Dictionary<(string From, string To), int>();
        for (var i = 0; i < OfficialChart.Length; i++)
        {
            for (var k = 0; k < OfficialChart[i].Length; k++)
            {
                var j = i + 1 + k;
                expected[(StationNames[i], StationNames[j])] = OfficialChart[i][k];
                expected[(StationNames[j], StationNames[i])] = OfficialChart[i][k];
            }
        }

        return expected;
    }

    private async Task<List<StationFareDto>> GetFaresAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"/api/station/fare?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<List<StationFareDto>>(body,
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? new List<StationFareDto>();
    }

    [Fact]
    public async Task EveryOrderedPairOfSixteenStations_ReturnsOfficialChartFare()
    {
        ResetDatabase();
        await RunSeederAsync();
        var stationIds = await LoadStationIdsAsync();
        var expected = BuildExpectedFares();
        Assert.Equal(16 * 15, expected.Count);

        var client = _factory.CreateClient();
        var mismatches = new List<string>();

        foreach (var from in StationNames)
        {
            foreach (var to in StationNames)
            {
                if (from == to)
                {
                    continue;
                }

                var fares = await GetFaresAsync(client,
                    $"fromStationId={stationIds[from]}&toStationId={stationIds[to]}");

                if (fares.Count != 1)
                {
                    mismatches.Add($"{from} -> {to}: expected one fare entry, got {fares.Count}");
                    continue;
                }

                var expectedFare = expected[(from, to)];
                if (fares[0].Fare != expectedFare)
                {
                    mismatches.Add($"{from} -> {to}: expected {expectedFare}, got {fares[0].Fare}");
                }
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task NoDestinationForm_FromMiddleStation_ReturnsOfficialChartFaresForEveryOtherStation()
    {
        ResetDatabase();
        await RunSeederAsync();
        var stationIds = await LoadStationIdsAsync();
        var expected = BuildExpectedFares();
        const string from = "Farmgate";

        var client = _factory.CreateClient();
        var fares = await GetFaresAsync(client, $"fromStationId={stationIds[from]}");

        Assert.Equal(15, fares.Count);
        var mismatches = new List<string>();
        foreach (var fare in fares)
        {
            if (fare.FromStation != from)
            {
                mismatches.Add($"entry has FromStation '{fare.FromStation}', expected '{from}'");
                continue;
            }

            var expectedFare = expected[(from, fare.ToStation)];
            if (fare.Fare != expectedFare)
            {
                mismatches.Add($"{from} -> {fare.ToStation}: expected {expectedFare}, got {fare.Fare}");
            }
        }

        Assert.Empty(mismatches);
        Assert.Equal(15, fares.Select(f => f.ToStation).Distinct().Count());
    }
}
