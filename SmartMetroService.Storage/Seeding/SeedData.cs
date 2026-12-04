namespace SmartMetroService.Storage.Seeding;

public sealed record SeedData(
    SeedSettings Settings,
    IReadOnlyList<SeedStation> Stations,
    IReadOnlyList<SeedDistance> Distances);

public sealed record SeedSettings(int UnitFare, int MinimumFare);

public sealed record SeedStation(int Order, string Name, string Location, double Latitude, double Longitude, bool IsActive);

public sealed record SeedDistance(string From, string To, double Km);
