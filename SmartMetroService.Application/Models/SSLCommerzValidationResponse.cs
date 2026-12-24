using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartMetroService.Application.Models;

public class SSLCommerzValidationResponse
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("tran_id")]
    public string? TranId { get; set; }

    [JsonPropertyName("val_id")]
    public string? ValId { get; set; }

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(StringOrNumberConverter))]
    public string? Amount { get; set; }

    // The currency the payment was started in; "currency" is the one SSLCommerz settles in.
    [JsonPropertyName("currency_type")]
    public string? CurrencyType { get; set; }

    [JsonPropertyName("bank_tran_id")]
    public string? BankTranId { get; set; }

    // "0" is safe, "1" is high risk.
    [JsonPropertyName("risk_level")]
    [JsonConverter(typeof(StringOrNumberConverter))]
    public string? RiskLevel { get; set; }
}

// SSLCommerz documents these fields as numbers but its samples read them as strings, so accept both.
public class StringOrNumberConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Number
            ? Encoding.UTF8.GetString(reader.ValueSpan)
            : reader.GetString();

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
