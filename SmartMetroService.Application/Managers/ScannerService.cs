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

    private async Task HandleRapidPassJourney(QrPayload qrPayload, QrCodeRequest qrCodeRequest)
    {
        var rapidPassId = Guid.Parse(qrPayload.TicketId);
        var repeatScanGate = RepeatScanGateOf(qrCodeRequest.Gate);
        await RejectRepeatScanAsync(rapidPassId, repeatScanGate);

        var rapidPass = await _unitOfWork.RapidPassRepository.GetByIdAsync(rapidPassId);

        if (rapidPass is null)
            throw new Exception("Rapid pass not found");

        var wallet = await _unitOfWork.WalletRepository.GetWalletByUserIdAsync(rapidPass.UserId);

        if (wallet is null)
            throw new Exception("Wallet not found");

        var balance = wallet.Balance;

        var settings = await _unitOfWork.AdminRepository.GetSettingsAsync();

        if (balance < settings.MinimumFare)
            throw new Exception("Insufficient Balance. Please recharge your wallet. Thank You!");

        var cacheKey = rapidPassId.ToString();
        var gate = qrCodeRequest.Gate.Trim();

        if (gate.Equals("Entry", StringComparison.OrdinalIgnoreCase))
        {
            if (await _cache.GetStringAsync(cacheKey) is not null)
                throw new ValidationException("Already inside. Please scan at the exit gate.");

            var entryData = new RapidPassJourneyCache
            {
                StationId = qrCodeRequest.StationId,
                EntryTime = DateTime.UtcNow,
                Gate = gate
            };

            await _cache.SetStringAsync(
                cacheKey,
                JsonSerializer.Serialize(entryData),
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1)
                });

            await TryAfterSavedScanAsync("entry marker", () => MarkScannedAsync(rapidPassId, repeatScanGate));

            return;
        }

        if (!gate.Equals("Exit", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Invalid gate");

        var cachedJourney = await _cache.GetStringAsync(cacheKey);
        if (cachedJourney is null)
            throw new Exception("No active journey found for this rapid pass");

        var entry = JsonSerializer.Deserialize<RapidPassJourneyCache>(cachedJourney);
        if (entry is null || !entry.Gate.Equals("Entry", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Invalid rapid pass journey data");

        var fare = await _stationService.GetFare(entry.StationId, qrCodeRequest.StationId);
        if (fare is null || fare.Count == 0)
            throw new Exception("Unable to calculate journey fare");

        if (fare[0].Fare > balance)
            throw new Exception("Insufficient Balance. Please recharge your wallet. Thank You!");

        var journey = new Journey
        {
            UserId = rapidPass.UserId,
            TicketType = TicketType.RapidPass,
            RapidPassId = rapidPass.Id,
            FromStationId = entry.StationId,
            ToStationId = qrCodeRequest.StationId,
            Fare = fare[0].Fare,
            StartAt = entry.EntryTime,
            EndAt = DateTime.UtcNow,
            JourneyStatus = JourneyStatus.Complete
        };

        await _unitOfWork.JourneyRepository.AddAsync(journey);
        wallet.Balance -= journey.Fare;
        await _unitOfWork.CompleteAsync();

        await TryAfterSavedScanAsync("open-trip removal", () => _cache.RemoveAsync(cacheKey));
        await TryAfterSavedScanAsync("repeat-scan marker", () => MarkScannedAsync(rapidPassId, repeatScanGate));
    }

    private sealed class RapidPassJourneyCache
    {
        public int StationId { get; set; }
        public DateTime EntryTime { get; set; }
        public string Gate { get; set; } = string.Empty;
    }

    private async Task HandleSingleJourneyTicket(QrPayload qrPayload, QrCodeRequest qrCodeRequest)
    {
        try
        {
            var ticketId = Guid.Parse(qrPayload.TicketId);
            var repeatScanGate = RepeatScanGateOf(qrCodeRequest.Gate);
            await RejectRepeatScanAsync(ticketId, repeatScanGate);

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

            await TryAfterSavedScanAsync("repeat-scan marker", () => MarkScannedAsync(ticketId, repeatScanGate));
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

        var fromStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.FromStationId ?? 0);
        var toStation = await _unitOfWork.StationRepository.GetStationByIdAsync(ticket.ToStationId ?? 0);


        if (currentStation?.StationOrder < Math.Min(fromStation.StationOrder,toStation.StationOrder) ||
            currentStation?.StationOrder > Math.Max(fromStation.StationOrder, toStation.StationOrder))
        {
            throw new Exception($"Wrong Entry!! Your Starting point is {ticket.FromStation}");
        }

        // The open trip is written before the ticket is saved InUse, so a cache failure leaves the ticket Fresh.
        var entry = new TicketEntryCache { StationId = stationId, EntryTime = DateTime.UtcNow };
        await _cache.SetStringAsync(
            TicketEntryKey(ticket.Id),
            JsonSerializer.Serialize(entry),
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1)
            });

        ticket.TicketStatus = TicketStatus.InUse;
        ticket.UpdatedAt = DateTime.Now;
        await _unitOfWork.CompleteAsync();
    }

    private async Task HandleInUseTicket(Ticket ticket, int stationId, string gate)
    {
        if (ticket.ExpiryTime < DateTime.Now)
        {
            ticket.ExpiryTime = DateTime.Now;
            await _unitOfWork.CompleteAsync();

            throw new Exception("This ticket has already expired. Please contact the help desk.");
        }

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
            throw new Exception($"Wrong Exit!! Your Exit point is {ticket.ToStation}");
        }

        var cachedEntry = await GetTicketEntryAsync(ticket.Id);

        int fromStationId;
        DateTime startAt;
        if (cachedEntry is not null)
        {
            fromStationId = cachedEntry.StationId;
            startAt = cachedEntry.EntryTime;
        }
        else
        {
            _logger.LogWarning("One-time ticket exit with no cached entry. Journey uses the ticket's from-station and last update time.");
            fromStationId = ticket.FromStationId ?? stationId;
            startAt = ticket.UpdatedAt.ToUniversalTime();
        }

        await _unitOfWork.JourneyRepository.AddAsync(new Journey
        {
            UserId = ticket.UserId,
            TicketType = TicketType.SingleJourney,
            TicketId = ticket.Id,
            FromStationId = fromStationId,
            ToStationId = stationId,
            Fare = ticket.Fare,
            StartAt = startAt,
            EndAt = DateTime.UtcNow,
            JourneyStatus = JourneyStatus.Complete
        });

        ticket.TicketStatus = TicketStatus.Used;
        ticket.UpdatedAt = DateTime.Now;
        await _unitOfWork.CompleteAsync();

        await TryAfterSavedScanAsync("open-trip removal", () => _cache.RemoveAsync(TicketEntryKey(ticket.Id)));
    }

    private async Task<TicketEntryCache?> GetTicketEntryAsync(Guid ticketId)
    {
        var cached = await _cache.GetStringAsync(TicketEntryKey(ticketId));

        return cached is null ? null : JsonSerializer.Deserialize<TicketEntryCache>(cached);
    }

    private static string TicketEntryKey(Guid ticketId) => $"ticket-entry:{ticketId}";

    private sealed class TicketEntryCache
    {
        public int StationId { get; set; }
        public DateTime EntryTime { get; set; }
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

    private async Task RejectRepeatScanAsync(Guid id, string? gate)
    {
        if (gate is null)
            return;

        if (await _cache.GetStringAsync(RepeatScanKey(id, gate)) is not null)
            throw new ValidationException("Already scanned. Please pass through.");
    }

    private Task MarkScannedAsync(Guid id, string? gate)
    {
        if (gate is null)
            return Task.CompletedTask;

        return _cache.SetStringAsync(
            RepeatScanKey(id, gate),
            "1",
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = RepeatScanWindow
            });
    }

    private static string RepeatScanKey(Guid id, string gate) => $"scan:{id}:{gate}";

    // The journey is already saved when these run, so a cache failure is logged and the scan still passes.
    // The log carries no ids and no QR content.
    private async Task TryAfterSavedScanAsync(string operation, Func<Task> cacheCall)
    {
        try
        {
            await cacheCall();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Cache update after a saved scan failed ({Operation}, {ExceptionType}).", operation, ex.GetType().Name);
        }
    }
}
