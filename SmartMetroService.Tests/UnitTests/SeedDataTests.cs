using SmartMetroService.Storage.Seeding;
using Xunit;

namespace SmartMetroService.Tests.UnitTests;

public class SeedDataTests
{
    [Fact]
    public void EmbeddedSeedFile_LoadsFromStorageAssembly()
    {
        var data = DatabaseSeeder.LoadDhakaMrtLine6();

        Assert.NotNull(data);
        Assert.NotEmpty(data.Stations);
        Assert.NotEmpty(data.Distances);
    }

    [Fact]
    public void Stations_AreSixteen_WithOrdersOneToSixteen_AndUniqueNames()
    {
        var data = DatabaseSeeder.LoadDhakaMrtLine6();

        Assert.Equal(16, data.Stations.Count);
        Assert.Equal(Enumerable.Range(1, 16), data.Stations.Select(s => s.Order).OrderBy(o => o));
        Assert.Equal(16, data.Stations.Select(s => s.Name).Distinct().Count());
        Assert.All(data.Stations, station => Assert.True(station.IsActive));
    }

    [Fact]
    public void Distances_AreFifteen_AndEachLinksConsecutiveStations()
    {
        var data = DatabaseSeeder.LoadDhakaMrtLine6();
        var orderByName = data.Stations.ToDictionary(s => s.Name, s => s.Order);

        Assert.Equal(15, data.Distances.Count);

        var fromOrders = data.Distances
            .Select(d => orderByName[d.From])
            .OrderBy(o => o)
            .ToList();
        Assert.Equal(Enumerable.Range(1, 15), fromOrders);

        Assert.All(data.Distances, d => Assert.Equal(orderByName[d.From] + 1, orderByName[d.To]));
    }

    [Fact]
    public void Distances_TotalUttaraNorthToMotijheel_IsEighteenPointSevenSeven()
    {
        var data = DatabaseSeeder.LoadDhakaMrtLine6();

        Assert.Equal(18.77, data.Distances.Sum(d => d.Km), 3);
    }

    [Fact]
    public void Settings_AreUnitFiveAndMinimumTwenty()
    {
        var data = DatabaseSeeder.LoadDhakaMrtLine6();

        Assert.Equal(5, data.Settings.UnitFare);
        Assert.Equal(20, data.Settings.MinimumFare);
    }
}
