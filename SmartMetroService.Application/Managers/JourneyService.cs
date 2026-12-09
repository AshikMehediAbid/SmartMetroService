using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Managers;

public class JourneyService : IJourneyService
{
    private const int MaxPageSize = 100;

    private readonly IUnitOfWork _unitOfWork;

    public JourneyService(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<PagedResponseDto<JourneyResponseDto>> GetJourneysOfUserAsync(string? userEmail, JourneyQueryDto query)
    {
        if (query.Page < 1)
            throw new ValidationException("Page must be 1 or greater.");

        if (query.PageSize < 1 || query.PageSize > MaxPageSize)
            throw new ValidationException($"Page size must be between 1 and {MaxPageSize}.");

        var fromUtc = ToUtc(query.From);
        var toUtc = ToUtc(query.To);

        if (fromUtc is not null && toUtc is not null && fromUtc > toUtc)
            throw new ValidationException("'from' must not be later than 'to'.");

        var userId = await GetCallerIdAsync(userEmail);

        var (items, totalCount) = await _unitOfWork.JourneyRepository.GetJourneysOfUserAsync(
            userId, query.TicketType, fromUtc, toUtc, query.Page, query.PageSize);

        return new PagedResponseDto<JourneyResponseDto>
        {
            Items = items.Select(ToDto).ToList(),
            TotalCount = totalCount,
            Page = query.Page,
            PageSize = query.PageSize
        };
    }

    public async Task<JourneyResponseDto> GetJourneyOfUserAsync(string? userEmail, int journeyId)
    {
        var userId = await GetCallerIdAsync(userEmail);

        var journey = await _unitOfWork.JourneyRepository.GetJourneyOfUserAsync(userId, journeyId);

        if (journey is null)
            throw new NotFoundException("Journey not found.");

        return ToDto(journey);
    }

    private async Task<Guid> GetCallerIdAsync(string? userEmail)
    {
        if (string.IsNullOrEmpty(userEmail))
            throw new UnauthorizedException("User not found");

        var user = await _unitOfWork.AccountRepository.GetUserByEmailAsync(userEmail);

        if (user is null)
            throw new UnauthorizedException("User not found");

        return user.Id;
    }

    // ASP.NET binds a value with an offset to Local and one without to Unspecified; both are read as the instant they name,
    // and an Unspecified value with no offset is taken as UTC.
    private static DateTime? ToUtc(DateTime? value)
    {
        if (value is null)
            return null;

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc),
        };
    }

    // The database returns datetime2 values as Unspecified; they are stored as UTC, so mark them as UTC on the way out.
    private static JourneyResponseDto ToDto(Journey journey)
    {
        return new JourneyResponseDto
        {
            Id = journey.Id,
            TicketType = journey.TicketType,
            RapidPassId = journey.RapidPassId,
            TicketId = journey.TicketId,
            FromStationName = journey.FromStation?.StationName,
            ToStationName = journey.ToStation?.StationName,
            Fare = journey.Fare,
            StartAt = DateTime.SpecifyKind(journey.StartAt, DateTimeKind.Utc),
            EndAt = journey.EndAt is null ? null : DateTime.SpecifyKind(journey.EndAt.Value, DateTimeKind.Utc),
            Status = journey.JourneyStatus
        };
    }
}
