using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Interfaces.IRepositories;

public interface IJourneyRepository : IRepository<Journey>
{
    Task<Journey?> GetOpenJourneyForRapidPassAsync(Guid rapidPassId);
    Task<Journey?> GetOpenJourneyForTicketAsync(Guid ticketId);

    // Completes the open journey only if it is still InProgress; returns the number of rows changed (0 or 1).
    Task<int> CloseOpenJourneyAsync(int journeyId, int toStationId, int fare, DateTime endAt);

    // TEMP (#56 transition): remove with the one-time fallback, 2 days after deploy (ADR 0004)
    // True when the one-time ticket has a journey row of any status.
    Task<bool> AnyJourneyForTicketAsync(Guid ticketId);

    // TEMP (#56 transition): remove with the RapidPass fallback, 1 day after deploy (ADR 0004)
    // True when the RapidPass has a Complete journey that started at this instant.
    Task<bool> HasCompletedRapidPassTripStartedAtAsync(Guid rapidPassId, DateTime startAt);

    // Read-only. fromUtc is inclusive and toUtc exclusive on StartAt; both must already be UTC.
    Task<(List<Journey> Items, int TotalCount)> GetJourneysOfUserAsync(Guid userId, TicketType? ticketType, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize);

    // Read-only. Null when the journey does not exist or belongs to another user.
    Task<Journey?> GetJourneyOfUserAsync(Guid userId, int journeyId);
}
