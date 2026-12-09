namespace SmartMetroService.Application.Exceptions;

// Thrown by the unit of work when a journey insert breaks an open-trip unique index: a second open trip for a
// RapidPass, or a second journey for a one-time ticket. The scanner turns it into the matching 400 message.
public sealed class JourneyConflictException : Exception
{
    public JourneyConflictException(Exception inner)
        : base("A journey already exists for this pass or ticket.", inner)
    {
    }
}
