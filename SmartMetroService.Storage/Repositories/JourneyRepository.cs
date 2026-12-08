using Microsoft.EntityFrameworkCore;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Sql;

namespace SmartMetroService.Storage.Repositories;

public class JourneyRepository : Repository<Journey>, IJourneyRepository
{
    public JourneyRepository(MyApplicationDbContext db) : base(db)
    {
    }

    public Task<Journey?> GetOpenJourneyForRapidPassAsync(Guid rapidPassId)
    {
        return _dbSet
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.InProgress);
    }

    public Task<Journey?> GetOpenJourneyForTicketAsync(Guid ticketId)
    {
        return _dbSet
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.TicketId == ticketId && j.JourneyStatus == JourneyStatus.InProgress);
    }

    public Task<int> CloseOpenJourneyAsync(int journeyId, int toStationId, int fare, DateTime endAt)
    {
        return _dbSet
            .Where(j => j.Id == journeyId && j.JourneyStatus == JourneyStatus.InProgress)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.ToStationId, toStationId)
                .SetProperty(j => j.Fare, fare)
                .SetProperty(j => j.EndAt, endAt)
                .SetProperty(j => j.JourneyStatus, JourneyStatus.Complete));
    }

    public Task<bool> AnyJourneyForTicketAsync(Guid ticketId)
    {
        return _dbSet.AnyAsync(j => j.TicketId == ticketId);
    }

    public Task<bool> HasCompletedRapidPassTripStartedAtAsync(Guid rapidPassId, DateTime startAt)
    {
        return _dbSet.AnyAsync(j =>
            j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.Complete && j.StartAt == startAt);
    }

    public Task<int> DeleteOpenJourneyAsync(int journeyId)
    {
        return _dbSet
            .Where(j => j.Id == journeyId && j.JourneyStatus == JourneyStatus.InProgress)
            .ExecuteDeleteAsync();
    }
}
