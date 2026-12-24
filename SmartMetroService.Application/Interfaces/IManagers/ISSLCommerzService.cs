using SmartMetroService.Application.Models;

namespace SmartMetroService.Application.Interfaces.IManagers;

public interface ISSLCommerzService
{
    Task<string> InitiatePaymentAsync(PurchaseTicketRequestDto paymentRequest, PaymentReturnAddress returnAddress);
    Task<SSLCommerzValidationResponse> ValidatePaymentAsync(string valId);
}
