using SmartMetroService.Storage.Seeding;

namespace SmartMetroService.Api.Configurations;

public static class DatabaseSeedConfig
{
    public static async Task SeedDatabaseAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var seeder = scope.ServiceProvider.GetRequiredService<DatabaseSeeder>();
        await seeder.SeedAsync();
    }
}
