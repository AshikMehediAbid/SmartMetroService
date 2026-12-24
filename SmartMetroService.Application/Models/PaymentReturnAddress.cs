namespace SmartMetroService.Application.Models;

/// <summary>Where an online payment comes back to, taken from the purchase request.</summary>
/// <param name="ApiBaseUrl">The address the client called this API on, without a trailing slash.</param>
/// <param name="FrontendOrigin">The front end that started the payment, or null when it is not a configured one.</param>
public record PaymentReturnAddress(string ApiBaseUrl, string? FrontendOrigin);
