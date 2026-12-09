using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Models;

public class JourneyResponseDto
{
    public int Id { get; set; }
    public TicketType TicketType { get; set; }
    public Guid? RapidPassId { get; set; }
    public Guid? TicketId { get; set; }
    public string? FromStationName { get; set; }
    public string? ToStationName { get; set; }
    public int Fare { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime? EndAt { get; set; }
    public JourneyStatus Status { get; set; }
}
