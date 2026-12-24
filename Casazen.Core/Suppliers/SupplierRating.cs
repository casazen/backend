namespace Casazen.Core.Suppliers;

public sealed record SupplierRating(decimal Average, int Count)
{
    public static SupplierRating From(double average, int count) =>
        new(Math.Round((decimal)average, 1, MidpointRounding.AwayFromZero), count);
}
