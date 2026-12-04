using SmartMetroService.Application.Fares;
using Xunit;

namespace SmartMetroService.Tests.UnitTests;

public class FareCalculatorTests
{
    [Theory]
    [InlineData(5, 4.0, 20, 20)]     // 20.0 -> 20
    [InlineData(5, 4.02, 20, 30)]    // 20.1 -> 30
    [InlineData(5, 4.98, 20, 30)]    // 24.9 -> 30
    [InlineData(5, 5.0, 20, 30)]     // 25.0 -> 30
    [InlineData(5, 6.0, 20, 30)]     // 30.0 -> 30
    [InlineData(5, 6.02, 20, 40)]    // 30.1 -> 40
    [InlineData(5, 1.0, 20, 20)]     // below the minimum: the minimum fare applies
    [InlineData(5, 6.000000000000001, 20, 30)]  // summed float noise must not push 30 up to 40
    [InlineData(5, 1.0, 25, 30)]     // minimum is not a multiple of 10: rounded up to 30
    public void Calculate_RoundsUpToNextTenTaka(int unitFare, double distance, int minimumFare, int expected)
    {
        var fare = FareCalculator.Calculate(unitFare, distance, minimumFare);

        Assert.Equal(expected, fare);
    }
}
