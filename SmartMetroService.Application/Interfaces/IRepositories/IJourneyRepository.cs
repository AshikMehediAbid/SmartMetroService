using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Interfaces.IRepositories;

public interface IJourneyRepository : IRepository<Journey>
{
    Task<Journey?> GetOpenJourneyForRapidPassAsync(Guid rapidPassId);
    Task<Journey?> GetOpenJourneyForTicketAsync(Guid ticketId);

    // Completes the open journey only if it is still InProgress; returns the number of rows changed (0 or 1).
    Task<int> CloseOpenJourneyAsync(int journeyId, int toStationId, int fare, DateTime endAt);
}
