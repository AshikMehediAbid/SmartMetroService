namespace SmartMetroService.Application.Models;

// The gateway name saved in Payment.PaymentProcessor when a payment starts. It decides which gateway may finish the
// payment. Finishing an AamarPay payment can replace it with the name from AamarPay's reply, such as "bKash".
public static class PaymentProcessors
{
    public const string SSLCommerz = "SSLCommerz";
    public const string AamarPay = "AamarPay";
}
