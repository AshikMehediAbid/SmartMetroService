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

    // TEMP (#56 transition): remove with the one-time fallback, 2 days after deploy (ADR 0004)
    public Task<bool> AnyJourneyForTicketAsync(Guid ticketId)
    {
        return _dbSet.AnyAsync(j => j.TicketId == ticketId);
    }

    // TEMP (#56 transition): remove with the RapidPass fallback, 1 day after deploy (ADR 0004)
    public Task<bool> HasCompletedRapidPassTripStartedAtAsync(Guid rapidPassId, DateTime startAt)
    {
        return _dbSet.AnyAsync(j =>
            j.RapidPassId == rapidPassId && j.JourneyStatus == JourneyStatus.Complete && j.StartAt == startAt);
    }

    public async Task<(List<Journey> Items, int TotalCount)> GetJourneysOfUserAsync(Guid userId, TicketType? ticketType, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize)
    {
        var query = _dbSet.AsNoTracking().Where(j => j.UserId == userId);

        if (ticketType is not null)
        {
            query = query.Where(j => j.TicketType == ticketType.Value);
        }

        if (fromUtc is not null)
        {
            query = query.Where(j => j.StartAt >= fromUtc.Value);
        }

        if (toUtc is not null)
        {
            query = query.Where(j => j.StartAt < toUtc.Value);
        }

        var totalCount = await query.CountAsync();

        // The offset can overflow int for a huge page number; a skip past the last row has no rows to return.
        var skip = (long)(page - 1) * pageSize;
        if (skip >= totalCount)
        {
            return ([], totalCount);
        }

        var items = await query
            .Include(j => j.FromStation)
            .Include(j => j.ToStation)
            .OrderByDescending(j => j.StartAt)
            .ThenByDescending(j => j.Id)
            .Skip((int)skip)
            .Take(pageSize)
            .ToListAsync();

        return (items, totalCount);
    }

    public Task<Journey?> GetJourneyOfUserAsync(Guid userId, int journeyId)
    {
        return _dbSet
            .AsNoTracking()
            .Include(j => j.FromStation)
            .Include(j => j.ToStation)
            .FirstOrDefaultAsync(j => j.UserId == userId && j.Id == journeyId);
    }
}
