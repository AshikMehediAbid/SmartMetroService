using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Interfaces.IRepositories;

public interface IJourneyRepository : IRepository<Journey>
{
    Task<Journey?> GetOpenJourneyForRapidPassAsync(Guid rapidPassId);
    Task<Journey?> GetOpenJourneyForTicketAsync(Guid ticketId);

    // Completes the open journey only if it is still InProgress; returns the number of rows changed (0 or 1).
    Task<int> CloseOpenJourneyAsync(int journeyId, int toStationId, int fare, DateTime endAt);

    // True when the one-time ticket has a journey row of any status.
    Task<bool> AnyJourneyForTicketAsync(Guid ticketId);

    // True when the RapidPass has a Complete journey that started at this instant.
    Task<bool> HasCompletedRapidPassTripStartedAtAsync(Guid rapidPassId, DateTime startAt);

    // Deletes the journey only if it is still InProgress; returns the number of rows deleted (0 or 1).
    Task<int> DeleteOpenJourneyAsync(int journeyId);
}
