using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Models;

public class JourneyQueryDto
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public TicketType? TicketType { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
}
