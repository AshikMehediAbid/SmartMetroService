using SmartMetroService.Application.Models;

namespace SmartMetroService.Application.Interfaces.IManagers;

public interface ISSLCommerzService
{
    Task<string> InitiatePaymentAsync(PurchaseTicketRequestDto paymentRequest, string? frontendOrigin = null);
    Task<SSLCommerzValidationResponse> ValidatePaymentAsync(string valId);
}
