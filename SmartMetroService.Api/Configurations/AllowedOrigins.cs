namespace SmartMetroService.Api.Configurations;

public static class AllowedOrigins
{
    // The front ends we trust, from Cors:AllowedOrigins, per environment.
    // A browser's Origin header never ends in '/', and origins are compared as exact strings, so a trailing
    // slash in config would silently block every request: strip it.
    public static string[] GetAllowedOrigins(this IConfiguration configuration) =>
        (configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
            .Select(origin => origin.Trim().TrimEnd('/'))
            .Where(origin => origin.Length > 0)
            .ToArray();
}
