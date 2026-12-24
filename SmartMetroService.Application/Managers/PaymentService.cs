using Microsoft.Extensions.Logging;
using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using System.Globalization;

namespace SmartMetroService.Application.Managers;

public class PaymentService : IPaymentService
{
    private readonly IStationService _stationService;
    private readonly IWalletService _walletService;
    private readonly ITicketService _ticketService;
    private readonly IAamarPayService _aamarPayService;
    private readonly ISSLCommerzService _sslCommerzService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        IStationService stationService, 
        IWalletService walletService, 
        ITicketService ticketService, 
        IAamarPayService aamarPayService,
        ISSLCommerzService sslCommerzService,
        IUnitOfWork unitOfWork,
        ILogger<PaymentService> logger)
    {
        _stationService = stationService;
        _walletService = walletService;
        _ticketService = ticketService;
        _aamarPayService = aamarPayService;
        _sslCommerzService = sslCommerzService;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }
    public async Task<string?> CompletePaymentAsync(PurchaseTicketRequestDto purchaseTicketRequest, PaymentReturnAddress returnAddress)
    {
        var paymentFor = purchaseTicketRequest.PaymentFor ?? PaymentFor.SingleJourney;
        // JSON accepts any integer for an enum, and an unknown value would skip the server-side fare below.
        if (!Enum.IsDefined(paymentFor))
            throw new ValidationException("Unknown payment purpose.");

        if (paymentFor == PaymentFor.SingleJourney)
        {
            var journeyFare = await _stationService.GetFare(purchaseTicketRequest.FromStationId ?? 0, purchaseTicketRequest.ToStationId ?? 0);
            if (journeyFare.Count == 0)
                throw new InvalidOperationException("No fare is available for the selected stations.");

            purchaseTicketRequest.Amount = journeyFare[0].Fare;
        }
        else if (purchaseTicketRequest.Amount <= 0)
        {
            throw new InvalidOperationException("Amount must be greater than zero.");
        }

        var fare = purchaseTicketRequest.Amount;
        if (purchaseTicketRequest.PaymentMethod == PaymentMethod.AccountBalance)
        {
            if (paymentFor != PaymentFor.SingleJourney)
                throw new NotSupportedException("Rapid pass and wallet recharge require online payment.");

            await HandleAccountPayment(purchaseTicketRequest, fare);
            await GenerateQrTicket(purchaseTicketRequest, fare, TicketType.SingleJourney);
            return null;
        }

        if (purchaseTicketRequest.PaymentMethod != PaymentMethod.Online)
        {
            throw new NotSupportedException("Unsupported payment method.");
        }

        purchaseTicketRequest.Amount = fare;
        return await _sslCommerzService.InitiatePaymentAsync(purchaseTicketRequest, returnAddress);
    }

    public async Task<PaymentStatusResponseDto?> GetPaymentStatusAsync(string merTxnId)
    {
        Payment? payment = await _unitOfWork.PaymentRepository.GetByMerTxnIdAsync(merTxnId);

        if (payment == null)
        {
            return null;
        }

        var paymentStatusResponse = new PaymentStatusResponseDto
        {
            TransactionId = payment.MerTxnId,
            Status = payment.Status,
            Amount = payment.Amount,
            Currency = payment.Currency,
            PaymentMethod = payment.PaymentProcessor,
            PgTransactionId = payment.PgTxnId,
            BankTransactionId = payment.BankTrxId,
            PaidAt = payment.PaidAt
        };

        return paymentStatusResponse;
    }

    public async Task<AamarPayValidationResponse> ValidatePaymentAsync(string mer_txnid)
    {
        var validationResult = await _aamarPayService.ValidatePaymentAsync(mer_txnid);
        return validationResult;
    }

    public async Task<bool> FinalizePaymentAsync(string merTxnId, AamarPayValidationResponse validationResult)
    {
        var payment = await _unitOfWork.PaymentRepository.GetByMerTxnIdAsync(merTxnId);
        if (payment == null || !string.Equals(payment.MerTxnId, validationResult.MerTxnId ?? merTxnId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Only the gateway that started a payment may finish it; otherwise the SSLCommerz checks could be skipped.
        if (payment.PaymentProcessor == PaymentProcessors.SSLCommerz)
        {
            return false;
        }

        if (string.Equals(payment.Status, "Paid", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(validationResult.PayStatus, "Successful", StringComparison.OrdinalIgnoreCase)
            || !decimal.TryParse(validationResult.Amount, out var gatewayAmount)
            || gatewayAmount != payment.Amount)
        {
            return false;
        }

        await MarkPaidAsync(payment, validationResult.PgTxnId, validationResult.BankTrxId, validationResult.PaymentProcessor);

        return true;
    }

    public async Task<bool> FinalizeSslCommerzPaymentAsync(string tranId, string valId)
    {
        var payment = await _unitOfWork.PaymentRepository.GetByMerTxnIdAsync(tranId);
        if (payment == null || payment.PaymentProcessor != PaymentProcessors.SSLCommerz)
        {
            return false;
        }

        if (string.Equals(payment.Status, "Paid", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var validation = await _sslCommerzService.ValidatePaymentAsync(valId);
        if (!IsVerified(payment, validation))
        {
            _logger.LogWarning(
                "SSLCommerz payment {TransactionId} was not accepted: validation status {ValidationStatus}",
                payment.MerTxnId, validation.Status);
            return false;
        }

        // SSLCommerz advises holding a high-risk payment until the customer is verified (ADR 0005).
        if (validation.RiskLevel != "0")
        {
            _logger.LogWarning(
                "SSLCommerz payment {TransactionId} is paid but not low risk ({RiskLevel}); held for a manual check",
                payment.MerTxnId, validation.RiskLevel);
            return false;
        }

        await MarkPaidAsync(payment, validation.ValId, validation.BankTranId, PaymentProcessors.SSLCommerz);

        return true;
    }

    // val_id comes from the browser, so it may belong to another, cheaper payment: match the transaction and amount too.
    private static bool IsVerified(Payment payment, SSLCommerzValidationResponse validation) =>
        validation.Status is "VALID" or "VALIDATED"
        && string.Equals(validation.TranId, payment.MerTxnId, StringComparison.Ordinal)
        && string.Equals(validation.CurrencyType, payment.Currency, StringComparison.OrdinalIgnoreCase)
        && decimal.TryParse(validation.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
        && amount == payment.Amount;

    private async Task MarkPaidAsync(Payment payment, string? pgTxnId, string? bankTrxId, string? paymentProcessor)
    {
        // The credit or ticket and the Paid status are saved in one transaction. If the final save fails, the
        // credit or ticket is rolled back too, so a retried callback cannot credit the wallet or issue a ticket twice.
        await using var transaction = await _unitOfWork.BeginTransactionAsync();

        if (payment.PaymentFor == (int)PaymentFor.WalletRecharge)
        {
            await _walletService.IncreaseWalletBalanceAsync(payment.UserEmail, payment.Amount);
        }
        else
        {
            var user = await _unitOfWork.AccountRepository.GetUserByEmailAsync(payment.UserEmail)
                ?? throw new InvalidOperationException("Payment user not found");

            await GenerateQrTicket(new PurchaseTicketRequestDto
            {
                FromStationId = payment.FromStationId,
                ToStationId = payment.ToStationId,
                UserEmail = user.Email
            }, (int)payment.Amount, (TicketType)payment.TicketType);
            payment.TicketGenerated = true;
        }

        payment.Status = "Paid";
        payment.PgTxnId = pgTxnId;
        payment.BankTrxId = bankTrxId;
        payment.PaymentProcessor = paymentProcessor ?? payment.PaymentProcessor;
        payment.PaidAt = DateTime.UtcNow;
        await _unitOfWork.CompleteAsync();

        await transaction.CommitAsync();
    }

    public async Task UpdatePaymentStatusAsync(string merTxnId, string status)
    {
        var payment = await _unitOfWork.PaymentRepository.GetByMerTxnIdAsync(merTxnId);
        if (payment == null || string.Equals(payment.Status, "Paid", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        payment.Status = status;
        await _unitOfWork.CompleteAsync();
    }

    private async Task GenerateQrTicket(PurchaseTicketRequestDto purchaseTicketRequestDto, int fare, TicketType type)
    {
        var request = new GenerateTicketRequestDto()
        {
            FromStationId = purchaseTicketRequestDto.FromStationId ?? 0,
            ToStationId = purchaseTicketRequestDto.ToStationId ?? 0,
            Fare = fare,
            UserEmail = purchaseTicketRequestDto.UserEmail,
            TicketType = type
        };

        await _ticketService.GenerateQrTicketAsync(request);
    }

    private async Task<int> HandleAccountPayment(PurchaseTicketRequestDto request, int fare)
    {
        var userBalance = await _walletService.GetWalletBalanceByEmailAsync(request.UserEmail);

        if (fare > userBalance)
        {
            throw new Exception("Insufficient Balance");
        }

        // Reduce Account Balance
        await _walletService.DecreaseWalletBalanceAsync(request.UserEmail, fare);

        return fare;
    }
}
