using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Sql;

namespace SmartMetroService.Storage.Seeding;

public class DatabaseSeeder
{
    private const string DhakaMrtLine6Resource = "SmartMetroService.Storage.SeedData.dhaka-mrt-line6.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly MyApplicationDbContext _db;
    private readonly ILogger<DatabaseSeeder> _logger;

    public DatabaseSeeder(MyApplicationDbContext db, ILogger<DatabaseSeeder> logger)
    {
        _db = db;
        _logger = logger;
    }

    public static SeedData LoadDhakaMrtLine6()
    {
        using var stream = typeof(DatabaseSeeder).Assembly.GetManifestResourceStream(DhakaMrtLine6Resource)
            ?? throw new InvalidOperationException($"Embedded seed file '{DhakaMrtLine6Resource}' was not found.");

        return JsonSerializer.Deserialize<SeedData>(stream, JsonOptions)
            ?? throw new InvalidOperationException($"Embedded seed file '{DhakaMrtLine6Resource}' is empty.");
    }

    // Startup must never fail because of seeding, so every problem is logged and swallowed here.
    public async Task SeedAsync(CancellationToken ct = default)
    {
        try
        {
            if (!await _db.Database.CanConnectAsync(ct))
            {
                _logger.LogWarning("Seed data skipped: the database is unreachable.");
                return;
            }

            var data = LoadDhakaMrtLine6();

            // One transaction: a failure part-way leaves no half-seeded tables.
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);

            await SeedStationsAsync(data, ct);
            await SeedDistancesAsync(data, ct);
            await SeedSettingsAsync(data.Settings, ct);

            await transaction.CommitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Seed data was not applied. The database may not be migrated; startup continues.");
        }
    }

    private async Task SeedStationsAsync(SeedData data, CancellationToken ct)
    {
        if (await _db.Stations.AnyAsync(ct))
        {
            _logger.LogInformation("Stations: the table already has rows, skipped seeding.");
            return;
        }

        var now = DateTime.UtcNow;
        _db.Stations.AddRange(data.Stations.Select(s => new Station
        {
            StationName = s.Name,
            StationLocation = s.Location,
            Latitude = s.Latitude,
            Longitude = s.Longitude,
            StationOrder = s.Order,
            IsActive = s.IsActive,
            CreatedAt = now,
            UpdatedAt = now
        }));

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Stations: seeded {Count} rows.", data.Stations.Count);
    }

    private async Task SeedDistancesAsync(SeedData data, CancellationToken ct)
    {
        if (await _db.StationDistances.AnyAsync(ct))
        {
            _logger.LogInformation("StationDistances: the table already has rows, skipped seeding.");
            return;
        }

        var names = data.Stations.Select(s => s.Name)
            .Concat(data.Distances.SelectMany(d => new[] { d.From, d.To }))
            .Distinct()
            .ToList();

        var idsByName = (await _db.Stations
                .Where(s => names.Contains(s.StationName))
                .Select(s => new { s.StationName, s.StationId })
                .ToListAsync(ct))
            .GroupBy(s => s.StationName)
            .ToDictionary(g => g.Key, g => g.Min(s => s.StationId));

        var missing = names.Where(name => !idsByName.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            _logger.LogWarning(
                "StationDistances: skipped seeding because {Count} station(s) from the seed file are missing: {Names}",
                missing.Count,
                string.Join(", ", missing));
            return;
        }

        var now = DateTime.UtcNow;
        _db.StationDistances.AddRange(data.Distances.Select(d => new StationDistance
        {
            FromStationId = idsByName[d.From],
            ToStationId = idsByName[d.To],
            Distance = d.Km,
            CreatedAt = now,
            UpdatedAt = now
        }));

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("StationDistances: seeded {Count} rows.", data.Distances.Count);
    }

    private async Task SeedSettingsAsync(SeedSettings settings, CancellationToken ct)
    {
        if (await _db.Settings.AnyAsync(ct))
        {
            _logger.LogInformation("Settings: the table already has rows, skipped seeding.");
            return;
        }

        var now = DateTime.UtcNow;
        _db.Settings.Add(new Settings
        {
            UnitFare = settings.UnitFare,
            MinimumFare = settings.MinimumFare,
            CreatedAt = now,
            UpdatedAt = now
        });

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Settings: seeded 1 row.");
    }
}
