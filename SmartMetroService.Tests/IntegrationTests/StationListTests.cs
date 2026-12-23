using System.Data.Common;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SmartMetroService.Api.Models;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Sql;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

public class StationListTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly QueryCounter _queries = new();

    public StationListTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<MyApplicationDbContext>(options =>
                    options.AddInterceptors(_queries))));
    }

    [Fact]
    public async Task Ascending_ReturnsStationsInOrderWithNeighbourDistances()
    {
        await AddThreeStationsAsync();

        var stations = await GetStationsAsync(orderBy: 1);

        Assert.Equal(new[] { "First", "Middle", "Last" }, stations.Select(s => s.StationName));
        AssertDistances(stations[0], previous: 0, next: 1.5);
        AssertDistances(stations[1], previous: 1.5, next: 2.5);
        AssertDistances(stations[2], previous: 2.5, next: 0);
    }

    [Fact]
    public async Task Descending_ReversesTheListButKeepsEachStationsDistances()
    {
        await AddThreeStationsAsync();

        var stations = await GetStationsAsync(orderBy: 0);

        Assert.Equal(new[] { "Last", "Middle", "First" }, stations.Select(s => s.StationName));
        AssertDistances(stations[0], previous: 2.5, next: 0);
        AssertDistances(stations[1], previous: 1.5, next: 2.5);
        AssertDistances(stations[2], previous: 0, next: 1.5);
    }

    [Fact]
    public async Task StationList_RunsTwoQueries()
    {
        await AddThreeStationsAsync();
        _queries.Count = 0;

        await GetStationsAsync(orderBy: 1);

        Assert.Equal(2, _queries.Count);
    }

    private async Task AddThreeStationsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyApplicationDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();

        var first = NewStation("First", order: 1);
        var middle = NewStation("Middle", order: 2);
        var last = NewStation("Last", order: 3);

        // Saved one by one, out of order, so station ids do not match the station order.
        foreach (var station in new[] { last, first, middle })
        {
            db.Stations.Add(station);
            await db.SaveChangesAsync();
        }

        db.StationDistances.AddRange(
            new StationDistance { FromStation = first, ToStation = middle, Distance = 1.5 },
            new StationDistance { FromStation = middle, ToStation = last, Distance = 2.5 });
        await db.SaveChangesAsync();
    }

    private static Station NewStation(string name, int order) => new()
    {
        StationName = name,
        StationLocation = "Somewhere",
        Latitude = 23.7,
        Longitude = 90.4,
        StationOrder = order,
        IsActive = true
    };

    private async Task<List<StationResponseDto>> GetStationsAsync(int orderBy)
    {
        var response = await _factory.CreateClient()
            .GetFromJsonAsync<ApiResponse<List<StationResponseDto>>>($"/api/station/{orderBy}");

        return response!.Data!;
    }

    private static void AssertDistances(StationResponseDto station, double previous, double next)
    {
        Assert.Equal(previous, station.DistanceFromPreviousStation);
        Assert.Equal(next, station.DistanceFromNextStation);
    }

    // Counts the SELECT commands EF Core sends to SQL Server.
    private sealed class QueryCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
