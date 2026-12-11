using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace SmartMetroService.Tests.IntegrationTests;

// CORS origins come from Cors:AllowedOrigins. The test host runs as Development, which allows http://localhost:4200.
// A preflight is answered by the CORS middleware before any controller runs, so these tests touch no data.
public class CorsPolicyTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string AnyRoute = "/api/station/1";

    private readonly WebApplicationFactory<Program> _factory;

    public CorsPolicyTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Preflight_FromConfiguredOrigin_IsAllowedWithCredentials()
    {
        var response = await SendPreflightAsync(_factory.CreateClient(), "http://localhost:4200");

        Assert.Equal("http://localhost:4200", AllowedOriginOf(response));
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Credentials", out var credentials));
        Assert.Equal("true", Assert.Single(credentials));
    }

    [Fact]
    public async Task Preflight_FromUnknownOrigin_GetsNoAllowOriginHeader()
    {
        var response = await SendPreflightAsync(_factory.CreateClient(), "https://not-our-frontend.example");

        Assert.Null(AllowedOriginOf(response));
    }

    [Fact]
    public async Task Preflight_OriginConfiguredWithTrailingSlash_StillMatchesBrowserOrigin()
    {
        // Browsers send the Origin header without a trailing slash; a slash in config must not block them.
        var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Cors:AllowedOrigins:0", "https://smart-metro-fe.vercel.app/"));

        var response = await SendPreflightAsync(factory.CreateClient(), "https://smart-metro-fe.vercel.app");

        Assert.Equal("https://smart-metro-fe.vercel.app", AllowedOriginOf(response));
    }

    private static Task<HttpResponseMessage> SendPreflightAsync(HttpClient client, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, AnyRoute);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "PUT");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");

        return client.SendAsync(request);
    }

    private static string? AllowedOriginOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values.Single() : null;
}
