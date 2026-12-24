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

    public static string? FindAllowedOrigin(this IConfiguration configuration, string? origin) =>
        configuration.GetAllowedOrigins()
            .FirstOrDefault(allowed => string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase));

    // The result page (the path of baseUrl) on the front end a payment was started from. The origin comes from the
    // request, so only a configured one is used: otherwise a callback would redirect passengers to any site.
    public static string ResolveResultUrl(this IConfiguration configuration, string? origin, string baseUrl)
    {
        var allowedOrigin = configuration.FindAllowedOrigin(origin);

        return allowedOrigin is not null && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            ? allowedOrigin + uri.AbsolutePath
            : baseUrl;
    }
}
