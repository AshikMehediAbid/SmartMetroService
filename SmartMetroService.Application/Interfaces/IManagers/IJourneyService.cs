using SmartMetroService.Application.Models;

namespace SmartMetroService.Application.Interfaces.IManagers;

public interface IJourneyService
{
    Task<PagedResponseDto<JourneyResponseDto>> GetJourneysOfUserAsync(string? userEmail, JourneyQueryDto query);
    Task<JourneyResponseDto> GetJourneyOfUserAsync(string? userEmail, int journeyId);
}
