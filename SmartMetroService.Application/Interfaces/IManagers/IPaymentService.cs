using SmartMetroService.Application.Models;

namespace SmartMetroService.Application.Interfaces.IManagers;

public interface IPaymentService
{
    Task<string?> CompletePaymentAsync(PurchaseTicketRequestDto purchaseTicketRequestDto, PaymentReturnAddress returnAddress);
    Task<PaymentStatusResponseDto?> GetPaymentStatusAsync(string merTxnId);
    Task<AamarPayValidationResponse> ValidatePaymentAsync(string mer_txnid);
    Task<bool> FinalizePaymentAsync(string merTxnId, AamarPayValidationResponse validationResult);
    Task<bool> FinalizeSslCommerzPaymentAsync(string tranId, string valId);
    Task UpdatePaymentStatusAsync(string merTxnId, string status);
}
