using SmartMetroService.Storage.Seeding;

namespace SmartMetroService.Api.Configurations;

public static class DatabaseSeedConfig
{
    public static async Task SeedDatabaseAsync(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Seeding:Enabled", true))
        {
            app.Logger.LogInformation("Seed data skipped: Seeding:Enabled is false.");
            return;
        }

        using var scope = app.Services.CreateScope();
        var seeder = scope.ServiceProvider.GetRequiredService<DatabaseSeeder>();
        await seeder.SeedAsync();
    }
}
