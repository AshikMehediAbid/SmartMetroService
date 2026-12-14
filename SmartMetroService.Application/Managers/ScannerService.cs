using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace SmartMetroService.Application.Managers;

public class ScannerService : IScannerService
{
    private static readonly TimeSpan RepeatScanWindow = TimeSpan.FromSeconds(10);

    // A single-journey passenger must exit within this time of the entry scan.
    private static readonly TimeSpan MaxTripDuration = TimeSpan.FromMinutes(100);

    private const string RepeatScanMessage = "Already scanned. Please pass through.";
    private const string AlreadyInsideMessage = "Already inside. Please scan at the exit gate.";
    private const string NoActiveRapidPassMessage = "No active journey found for this rapid pass";
    private const string NoActiveTicketMessage = "No active journey found for this ticket";
    private const string InsufficientBalanceMessage = "Insufficient Balance. Please recharge your wallet. Thank You!";
    private const string TicketExitGateMessage = "Scan your Qr ticket in the Exit Gate. Thank you";
    private const string InvalidStationMessage = "Invalid station";
    private const string TripTimeLimitExceededMessage =
        "You have exceeded the 100-minute travel time limit. Please contact the station office.";

    private readonly IEncryptionService _encryptionService;
    private readonly ITicketService _ticketService;
    private readonly IStationService _stationService;
    private readonly IDistributedCache _cache;
    private readonly ILogger<ScannerService> _logger;

    private readonly IUnitOfWork _unitOfWork;

    public ScannerService(
        IEncryptionService encryptionService,
        ITicketService ticketService,
        IStationService stationService,
        IDistributedCache cache,
        IUnitOfWork unitOfWork,
        ILogger<ScannerService> logger)
    {
        _encryptionService = encryptionService;
        _ticketService = ticketService;
        _stationService = stationService;
        _cache = cache;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }

    public async Task ValidateQrData(QrCodeRequest qrCodeRequest)
    {
        try
        {
            var ticketData = _encryptionService.Decrypt(qrCodeRequest.QrCode);

            var qrPayload = JsonSerializer.Deserialize<QrPayload>(ticketData);

            if(qrPayload is null)
            {
                throw new Exception("Invalid QR code data");
            }

            if(qrPayload.QrType == TicketType.SingleJourney.ToString())
            {
                await HandleSingleJourneyTicket(qrPayload, qrCodeRequest);
            }
            else
            {
                await HandleRapidPassJourney(qrPayload, qrCodeRequest);
            }

        }
        catch (Exception ex)
        {
            throw new Exception(ex.Message);
        }


    }

    // The open trip lives in Journeys (InProgress). The filtered unique index allows only one per RapidPass.
    private async Task HandleRapidPassJourney(QrPayload qrPayload, QrCodeRequest qrCodeRequest)
    {
        var rapidPassId = Guid.Parse(qrPayload.TicketId);
        var repeatScanGate = RepeatScanGateOf(qrCodeRequest.Gate);
        await RejectRepeatScanAsync(rapidPassId, repeatScanGate);
        await EnsureStationExistsAsync(qrCodeRequest.StationId);

        var rapidPass = await _unitOfWork.RapidPassRepository.GetByIdAsync(rapidPassId);

        if (rapidPass is null)
            throw new Exception("Rapid pass not found");

        var wallet = await _unitOfWork.WalletRepository.GetWalletByUserIdAsync(rapidPass.UserId);

        if (wallet is null)
            throw new Exception("Wallet not found");

        var settings = await _unitOfWork.AdminRepository.GetSettingsAsync();

        if (wallet.Balance < settings.MinimumFare)
            throw new Exception(InsufficientBalanceMessage);

        var gate = qrCodeRequest.Gate.Trim();

        if (gate.Equals("Entry", StringComparison.OrdinalIgnoreCase))
        {
            await OpenRapidPassJourneyAsync(rapidPass, qrCodeRequest.StationId);
        }
        else if (gate.Equals("Exit", StringComparison.OrdinalIgnoreCase))
        {
            await CloseRapidPassJourneyAsync(rapidPass, wallet.Id, qrCodeRequest.StationId);
        }
        else
        {
            throw new Exception("Invalid gate");
        }

        await TryMarkScannedAsync(rapidPassId, repeatScanGate);
    }

    private async Task OpenRapidPassJourneyAsync(RapidPass rapidPass, int stationId)
    {
        if (await _unitOfWork.JourneyRepository.GetOpenJourneyForRapidPassAsync(rapidPass.Id) is not null)
            throw new ValidationException(AlreadyInsideMessage);

        // ToStationId is required; it holds the entry station until the exit overwrites it.
        await _unitOfWork.JourneyRepository.AddAsync(new Journey
        {
            UserId = rapidPass.UserId,
            TicketType = TicketType.RapidPass,
            RapidPassId = rapidPass.Id,
            FromStationId = stationId,
            ToStationId = stationId,
            Fare = 0,
            StartAt = DateTime.UtcNow,
            EndAt = null,
            JourneyStatus = JourneyStatus.InProgress
        });

        await SaveOpenTripAsync(AlreadyInsideMessage);
    }

    // The fare is computed on the server, then the close and the debit are saved in one transaction.
    // A failed debit rolls the close back, so the trip stays open.
    private async Task CloseRapidPassJourneyAsync(RapidPass rapidPass, Guid walletId, int stationId)
    {
        var open = await _unitOfWork.JourneyRepository.GetOpenJourneyForRapidPassAsync(rapidPass.Id);

        if (open is null)
        {
            // TEMP (#56 transition): a trip opened before ADR 0004 exists only as the legacy Redis key.
            await MaterializeAndCloseLegacyRapidPassTripAsync(rapidPass, walletId, stationId);
        }
        else
        {
            await CloseOpenRapidPassTripAsync(open, walletId, stationId);
        }

        // TEMP (#56 transition): any successful exit ends the trip, so a leftover legacy key cannot charge a later exit.
        await RemoveLegacyRapidPassEntryAsync(rapidPass.Id);
    }

    private async Task CloseOpenRapidPassTripAsync(Journey open, Guid walletId, int stationId)
    {
        var fare = await FareBetweenAsync(open.FromStationId, stationId);

        await using var transaction = await _unitOfWork.BeginTransactionAsync();

        if (await _unitOfWork.JourneyRepository.CloseOpenJourneyAsync(open.Id, stationId, fare, DateTime.UtcNow) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(RepeatScanMessage);
        }

        if (await _unitOfWork.WalletRepository.TryDebitAsync(walletId, fare) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(InsufficientBalanceMessage);
        }

        await transaction.CommitAsync();
    }

    private async Task<int> FareBetweenAsync(int fromStationId, int toStationId)
    {
        var fare = await _stationService.GetFare(fromStationId, toStationId);

        if (fare is null || fare.Count == 0)
            throw new Exception("Unable to calculate journey fare");

        return fare[0].Fare;
    }

#region Transition fallback: legacy RapidPass Redis trips — remove one day after deploy (ADR 0004)

    // TEMP (#56 transition): materializes and closes a trip opened before ADR 0004 that exists only as the legacy key.
    // The row, its close and its debit are one transaction, so no other request can see an InProgress row.
    private async Task MaterializeAndCloseLegacyRapidPassTripAsync(RapidPass rapidPass, Guid walletId, int stationId)
    {
        var entry = await ReadLegacyRapidPassEntryAsync(rapidPass.Id);

        if (entry is null)
            throw new ValidationException(NoActiveRapidPassMessage);

        // A concurrent exit already closed this trip: nothing is written, and the stale key goes.
        if (await _unitOfWork.JourneyRepository.HasCompletedRapidPassTripStartedAtAsync(rapidPass.Id, entry.EntryTime))
        {
            await RemoveLegacyRapidPassEntryAsync(rapidPass.Id);
            throw new ValidationException(NoActiveRapidPassMessage);
        }

        var fare = await FareBetweenAsync(entry.StationId, stationId);

        var journey = new Journey
        {
            UserId = rapidPass.UserId,
            TicketType = TicketType.RapidPass,
            RapidPassId = rapidPass.Id,
            FromStationId = entry.StationId,
            ToStationId = entry.StationId,
            Fare = 0,
            StartAt = entry.EntryTime,
            EndAt = null,
            JourneyStatus = JourneyStatus.InProgress
        };

        await using var transaction = await _unitOfWork.BeginTransactionAsync();

        await _unitOfWork.JourneyRepository.AddAsync(journey);

        try
        {
            await _unitOfWork.CompleteAsync();
        }
        catch (JourneyConflictException)
        {
            // Another open row got there first: roll back and close that row through the normal path.
            await transaction.RollbackAsync();

            var open = await _unitOfWork.JourneyRepository.GetOpenJourneyForRapidPassAsync(rapidPass.Id)
                ?? throw new ValidationException(NoActiveRapidPassMessage);

            await CloseOpenRapidPassTripAsync(open, walletId, stationId);
            return;
        }

        // A concurrent exit may have completed this trip between our pre-check and the insert.
        if (await _unitOfWork.JourneyRepository.HasCompletedRapidPassTripStartedAtAsync(rapidPass.Id, entry.EntryTime))
        {
            await transaction.RollbackAsync();
            await RemoveLegacyRapidPassEntryAsync(rapidPass.Id);
            throw new ValidationException(NoActiveRapidPassMessage);
        }

        if (await _unitOfWork.JourneyRepository.CloseOpenJourneyAsync(journey.Id, stationId, fare, DateTime.UtcNow) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(RepeatScanMessage);
        }

        if (await _unitOfWork.WalletRepository.TryDebitAsync(walletId, fare) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(InsufficientBalanceMessage);
        }

        await transaction.CommitAsync();

        _logger.LogWarning("legacy RapidPass trip materialized");
    }

    // TEMP (#56 transition): reads the legacy key.
    // Redis is advisory here: a failed read or an unknown station means the trip is treated as absent.
    private async Task<LegacyRapidPassEntry?> ReadLegacyRapidPassEntryAsync(Guid rapidPassId)
    {
        string? cached;
        try
        {
            cached = await _cache.GetStringAsync(rapidPassId.ToString());
        }
        catch (Exception ex)
        {
            LogCacheFailure("legacy trip read", ex);
            return null;
        }

        if (cached is null)
            return null;

        LegacyRapidPassEntry? entry;
        try
        {
            entry = JsonSerializer.Deserialize<LegacyRapidPassEntry>(cached);
        }
        catch (JsonException)
        {
            return null;
        }

        if (entry is null || !string.Equals(entry.Gate, "Entry", StringComparison.OrdinalIgnoreCase))
            return null;

        // The key is trusted only within its Redis lifetime: not in the future, and not older than a day.
        if (entry.EntryTime.Kind != DateTimeKind.Utc)
            entry.EntryTime = entry.EntryTime.ToUniversalTime();

        var now = DateTime.UtcNow;
        if (entry.EntryTime > now.AddMinutes(1) || entry.EntryTime < now.AddDays(-1))
            return null;

        if (await _unitOfWork.StationRepository.GetStationByIdAsync(entry.StationId) is null)
            return null;

        return entry;
    }

    // TEMP (#56 transition): removes the legacy key.
    // Any successful RapidPass exit ends the trip, so a leftover key cannot charge a later exit. Advisory.
    private async Task RemoveLegacyRapidPassEntryAsync(Guid rapidPassId)
    {
        try
        {
            await _cache.RemoveAsync(rapidPassId.ToString());
        }
        catch (Exception ex)
        {
            LogCacheFailure("legacy trip removal", ex);
        }
    }

    // TEMP (#56 transition): the pre-ADR 0004 Redis value for an open RapidPass trip, written by master with default JSON settings.
    private sealed class LegacyRapidPassEntry
    {
        public int StationId { get; set; }
        public DateTime EntryTime { get; set; }
        public string Gate { get; set; } = string.Empty;
    }

#endregion

#region Transition fallback: legacy one-time trips — remove two days after deploy (max ticket lifetime) (ADR 0004)

    // TEMP (#56 transition): a ticket InUse before ADR 0004 has no journey row; the exit writes its trip first.
    // The values are the ones the entry would have written.
    private async Task<Journey?> MaterializeLegacyOneTimeTripAsync(Ticket ticket, int exitStationId)
    {
        if (await _unitOfWork.JourneyRepository.AnyJourneyForTicketAsync(ticket.Id))
            return null;

        var fromStationId = ticket.FromStationId ?? exitStationId;
        var journey = new Journey
        {
            UserId = ticket.UserId,
            TicketType = TicketType.SingleJourney,
            TicketId = ticket.Id,
            FromStationId = fromStationId,
            ToStationId = fromStationId,
            Fare = ticket.Fare,
            StartAt = ticket.UpdatedAt == default ? DateTime.UtcNow : ticket.UpdatedAt.ToUniversalTime(),
            EndAt = null,
            JourneyStatus = JourneyStatus.InProgress
        };

        // An overstayed exit is rejected before the row is written, so a rejected legacy exit saves nothing.
        EnsureWithinTripTimeLimit(journey.StartAt);

        await _unitOfWork.JourneyRepository.AddAsync(journey);

        try
        {
            await _unitOfWork.CompleteAsync();
        }
        catch (JourneyConflictException)
        {
            // A concurrent exit materialized the trip first; continue with its open row.
            return await _unitOfWork.JourneyRepository.GetOpenJourneyForTicketAsync(ticket.Id);
        }

        _logger.LogWarning("legacy one-time trip materialized");
        return journey;
    }

#endregion

    private async Task HandleSingleJourneyTicket(QrPayload qrPayload, QrCodeRequest qrCodeRequest)
    {
        try
        {
            var ticketId = Guid.Parse(qrPayload.TicketId);
            var repeatScanGate = RepeatScanGateOf(qrCodeRequest.Gate);
            await RejectRepeatScanAsync(ticketId, repeatScanGate);
            await EnsureStationExistsAsync(qrCodeRequest.StationId);

            Ticket ticket = await _ticketService.GetTicketByIdAsync(ticketId);

            if (ticket.TicketStatus == TicketStatus.Fresh)
            {
                await HandleFreshTicket(ticket, qrCodeRequest.StationId, qrCodeRequest.Gate);
            }

            else if (ticket.TicketStatus == TicketStatus.InUse)
            {
                await HandleInUseTicket(ticket, qrCodeRequest.StationId, qrCodeRequest.Gate);
            }

            else if (ticket.TicketStatus == TicketStatus.Used)
            {
                throw new Exception("This ticket is already been used");
            }

            else if (ticket.TicketStatus == TicketStatus.Expired)
            {
                throw new Exception("This ticket is already expire. Use A new ticket");
            }

            await TryMarkScannedAsync(ticketId, repeatScanGate);
        }
        catch (Exception ex)
        {
            throw new Exception(ex.Message);
        }
    }

    private async Task HandleFreshTicket(Ticket ticket, int stationId, string gate)
    {
        if (ticket.ExpiryTime < DateTime.Now)
        {
            ticket.ExpiryTime = DateTime.Now;
            await _unitOfWork.CompleteAsync();

            throw new Exception("This ticket is already expire. Use A new ticket");
        }

        if (gate == "Exit")
        {
            throw new Exception("Scan your Qr ticket in the Entry Gate. Thank you");
        }

        var currentStation = await _unitOfWork.StationRepository.GetStationByIdAsync(stationId);

        if(ticket.FromStationId == null || ticket.ToStationId == null)
        {
            throw new Exception("Invalid station information.");
        }

        var fromStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.FromStationId ?? 0);
        var toStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.ToStationId ?? 0);

        if (fromStation == null || toStation == null)
        {
            throw new Exception("Invalid station information.");
        }

        if (currentStation?.StationOrder < Math.Min(fromStation.StationOrder,toStation.StationOrder) ||
            currentStation?.StationOrder > Math.Max(fromStation.StationOrder, toStation.StationOrder))
        {
            throw new Exception($"Wrong Entry!! Your Starting point is {ticket.FromStation.StationName}");
        }

        // The open trip and the InUse status are saved together, so a second concurrent entry changes nothing.
        await _unitOfWork.JourneyRepository.AddAsync(new Journey
        {
            UserId = ticket.UserId,
            TicketType = TicketType.SingleJourney,
            TicketId = ticket.Id,
            FromStationId = stationId,
            ToStationId = stationId,
            Fare = ticket.Fare,
            StartAt = DateTime.UtcNow,
            EndAt = null,
            JourneyStatus = JourneyStatus.InProgress
        });

        ticket.TicketStatus = TicketStatus.InUse;
        ticket.UpdatedAt = DateTime.Now;
        await SaveOpenTripAsync(TicketExitGateMessage);
    }

    private async Task HandleInUseTicket(Ticket ticket, int stationId, string gate)
    {
        if (gate == "Entry")
        {
            throw new Exception("Scan your Qr ticket in the Exit Gate. Thank you");
        }

        var currentStation = await _unitOfWork.StationRepository.GetStationByIdAsync(stationId);

        var fromStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.FromStationId ?? 0);
        var toStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.ToStationId ?? 0);

        if (currentStation?.StationOrder < Math.Min(fromStation.StationOrder, toStation.StationOrder) ||
            currentStation?.StationOrder > Math.Max(fromStation.StationOrder, toStation.StationOrder))
        {
            throw new Exception($"Wrong Exit!! Your Exit point is {ticket.ToStation.StationName}");
        }

        // TEMP (#56 transition): a one-time trip with no journey row, opened before ADR 0004, is materialized here.
        var open = await _unitOfWork.JourneyRepository.GetOpenJourneyForTicketAsync(ticket.Id)
            ?? await MaterializeLegacyOneTimeTripAsync(ticket, stationId)
            ?? throw new ValidationException(NoActiveTicketMessage);

        EnsureWithinTripTimeLimit(open.StartAt);

        // The journey is completed and the ticket marked Used in one transaction; a lost race rolls both back.
        await using var transaction = await _unitOfWork.BeginTransactionAsync();

        if (await _unitOfWork.JourneyRepository.CloseOpenJourneyAsync(open.Id, stationId, open.Fare, DateTime.UtcNow) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(RepeatScanMessage);
        }

        if (await _unitOfWork.TicketRepository.TryMarkUsedAsync(ticket.Id) == 0)
        {
            await transaction.RollbackAsync();
            throw new ValidationException(RepeatScanMessage);
        }

        await transaction.CommitAsync();
    }

    // Inside the gates the ticket's ExpiryTime no longer applies: the trip must end within the time limit.
    // An overstayed trip is left open (ticket InUse) for the station office to resolve.
    // StartAt is stored as UTC by every writer but read back with Kind Unspecified, hence SpecifyKind.
    private static void EnsureWithinTripTimeLimit(DateTime startAtUtc)
    {
        if (DateTime.UtcNow - DateTime.SpecifyKind(startAtUtc, DateTimeKind.Utc) > MaxTripDuration)
            throw new ValidationException(TripTimeLimitExceededMessage);
    }

    // An unknown station would otherwise reach the database and fail on a foreign key.
    private async Task EnsureStationExistsAsync(int stationId)
    {
        if (await _unitOfWork.StationRepository.GetStationByIdAsync(stationId) is null)
            throw new ValidationException(InvalidStationMessage);
    }

    // A unique-index violation on insert means another entry got there first; it gets the same answer as an open trip.
    private async Task SaveOpenTripAsync(string conflictMessage)
    {
        try
        {
            await _unitOfWork.CompleteAsync();
        }
        catch (JourneyConflictException)
        {
            throw new ValidationException(conflictMessage);
        }
    }

    private static string? RepeatScanGateOf(string gate)
    {
        var normalized = gate.Trim();

        if (normalized.Equals("Entry", StringComparison.OrdinalIgnoreCase))
            return "entry";

        if (normalized.Equals("Exit", StringComparison.OrdinalIgnoreCase))
            return "exit";

        return null;
    }

    // The 10-second marker is advisory. If Redis cannot be read, the scan carries on and the database checks decide.
    private async Task RejectRepeatScanAsync(Guid id, string? gate)
    {
        if (gate is null)
            return;

        bool scannedRecently;
        try
        {
            scannedRecently = await _cache.GetStringAsync(RepeatScanKey(id, gate)) is not null;
        }
        catch (Exception ex)
        {
            LogCacheFailure("repeat-scan marker read", ex);
            return;
        }

        if (scannedRecently)
            throw new ValidationException(RepeatScanMessage);
    }

    // Written only after a successful scan. A failed write is logged; the scan still passes.
    private async Task TryMarkScannedAsync(Guid id, string? gate)
    {
        if (gate is null)
            return;

        try
        {
            await _cache.SetStringAsync(
                RepeatScanKey(id, gate),
                "1",
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = RepeatScanWindow
                });
        }
        catch (Exception ex)
        {
            LogCacheFailure("repeat-scan marker write", ex);
        }
    }

    private static string RepeatScanKey(Guid id, string gate) => $"scan:{id}:{gate}";

    // The log carries the operation and the exception type only: no ids and no QR content.
    private void LogCacheFailure(string operation, Exception ex)
    {
        _logger.LogWarning("Cache call failed ({Operation}, {ExceptionType}).", operation, ex.GetType().Name);
    }
}
