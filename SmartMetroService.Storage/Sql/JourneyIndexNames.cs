namespace SmartMetroService.Storage.Sql;

// The unique journey indexes. MyApplicationDbContext names them, and UnitOfWork matches their names in SQL Server errors.
public static class JourneyIndexNames
{
    public const string RapidPassOpen = "IX_Journeys_RapidPassId_Open";
    public const string TicketId = "IX_Journeys_TicketId";
}
