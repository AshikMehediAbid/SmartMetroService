using System.Text.Json.Serialization;

namespace SmartMetroService.Application.Models;

public class SSLCommerzInitResponse
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("failedreason")]
    public string? FailedReason { get; set; }

    [JsonPropertyName("GatewayPageURL")]
    public string? GatewayPageUrl { get; set; }
}
