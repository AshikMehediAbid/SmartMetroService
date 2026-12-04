namespace SmartMetroService.Application.Fares;

public static class FareCalculator
{
    public static int Calculate(int unitFare, double distance, int minimumFare)
    {
        // Convert the distance to decimal before multiplying: a double rounds to 15 significant digits here, which
        // removes float noise from summed distances (6.000000000000001 km must not round up to 40 taka).
        decimal raw = Math.Max(unitFare * (decimal)distance, minimumFare);

        return (int)(Math.Ceiling(raw / 10m) * 10m);
    }
}
