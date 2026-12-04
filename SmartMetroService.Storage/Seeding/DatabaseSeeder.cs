using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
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
    // The seeder uses the DbContext directly because it is startup infrastructure with its own explicit transaction,
    // not a request flow. If EnableRetryOnFailure is ever added, the transaction must move inside
    // Database.CreateExecutionStrategy().ExecuteAsync.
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

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            await AcquireSeedLockAsync(ct);

            var stationsEmpty = !await _db.Stations.AnyAsync(ct);
            var distancesEmpty = !await _db.StationDistances.AnyAsync(ct);
            var settingsEmpty = !await _db.Settings.AnyAsync(ct);

            if (stationsEmpty && distancesEmpty && settingsEmpty)
            {
                await SeedAllAsync(data, ct);
                await transaction.CommitAsync(ct);
                _logger.LogInformation(
                    "Seed data applied: {Stations} stations, {Distances} distances, 1 settings row.",
                    data.Stations.Count,
                    data.Distances.Count);
                return;
            }

            await transaction.CommitAsync(ct);

            if (!stationsEmpty && !distancesEmpty && !settingsEmpty)
            {
                _logger.LogInformation("Seed data skipped: the database is already seeded.");
                return;
            }

            var tables = new (string Name, bool IsEmpty)[]
            {
                ("Stations", stationsEmpty),
                ("StationDistances", distancesEmpty),
                ("Settings", settingsEmpty)
            };
            _logger.LogError(
                "Seed data not applied: the seed tables are only partly filled. Empty: {Empty}. With rows: {Filled}. "
                + "Stations and fares will be missing until the tables are fixed by hand.",
                string.Join(", ", tables.Where(t => t.IsEmpty).Select(t => t.Name)),
                string.Join(", ", tables.Where(t => !t.IsEmpty).Select(t => t.Name)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Seed data was not applied: stations and fares will be missing. "
                + "The database may not be migrated; startup continues.");
        }
    }

    // Stops two instances starting at once from both seeding. The lock is owned by the transaction,
    // so it is released on commit or rollback.
    private async Task AcquireSeedLockAsync(CancellationToken ct)
    {
        var result = new SqlParameter("@result", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await _db.Database.ExecuteSqlRawAsync(
            "EXEC @result = sp_getapplock @Resource = 'SmartMetroService.Seed', "
            + "@LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000",
            new object[] { result }, ct);
        if ((int)result.Value! < 0)
        {
            throw new InvalidOperationException("Could not acquire the seed lock.");
        }
    }

    private async Task SeedAllAsync(SeedData data, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        var stations = data.Stations.Select(s => new Station
        {
            StationName = s.Name,
            StationLocation = s.Location,
            Latitude = s.Latitude,
            Longitude = s.Longitude,
            StationOrder = s.Order,
            IsActive = s.IsActive,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();
        var stationsByName = stations.ToDictionary(s => s.StationName);

        _db.Stations.AddRange(stations);
        _db.StationDistances.AddRange(data.Distances.Select(d => new StationDistance
        {
            FromStation = stationsByName[d.From],
            ToStation = stationsByName[d.To],
            Distance = d.Km,
            CreatedAt = now,
            UpdatedAt = now
        }));
        _db.Settings.Add(new Settings
        {
            UnitFare = data.Settings.UnitFare,
            MinimumFare = data.Settings.MinimumFare,
            CreatedAt = now,
            UpdatedAt = now
        });

        await _db.SaveChangesAsync(ct);
    }
}
