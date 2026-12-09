using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartMetroService.Api.Models;
using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Models;
using System.Security.Claims;

namespace SmartMetroService.Api.Controllers;

[Route("api/journeys")]
[ApiController]
public class JourneyController : ControllerBase
{
    private readonly IJourneyService _journeyService;
    private readonly ILogger<JourneyController> _logger;

    public JourneyController(IJourneyService journeyService, ILogger<JourneyController> logger)
    {
        _journeyService = journeyService;
        _logger = logger;
    }

    [Authorize]
    [HttpGet]
    [Route("")]
    public async Task<IActionResult> GetJourneys([FromQuery] JourneyQueryDto query)
    {
        try
        {
            var userEmail = User.FindFirstValue(ClaimTypes.Email);
            var journeys = await _journeyService.GetJourneysOfUserAsync(userEmail, query);
            return Ok(new ApiResponse<PagedResponseDto<JourneyResponseDto>> { Data = journeys });
        }
        catch (ValidationException ex)
        {
            return BadRequest(new ApiResponse<object> { Message = ex.Message });
        }
        catch (UnauthorizedException ex)
        {
            return Unauthorized(new ApiResponse<object> { Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load journey history.");
            return StatusCode(500, new ApiResponse<object> { Message = "An unexpected error occurred." });
        }
    }

    [Authorize]
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetJourney(int id)
    {
        try
        {
            var userEmail = User.FindFirstValue(ClaimTypes.Email);
            var journey = await _journeyService.GetJourneyOfUserAsync(userEmail, id);
            return Ok(new ApiResponse<JourneyResponseDto> { Data = journey });
        }
        catch (NotFoundException)
        {
            return NotFound(new ApiResponse<object> { Message = "Journey not found." });
        }
        catch (UnauthorizedException ex)
        {
            return Unauthorized(new ApiResponse<object> { Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load journey {JourneyId}.", id);
            return StatusCode(500, new ApiResponse<object> { Message = "An unexpected error occurred." });
        }
    }
}
