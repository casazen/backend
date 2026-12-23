using System.Globalization;

namespace Casazen.Core.ServiceRequests;

public static class ServiceRequestNumbers
{
    public static string Format(long number) => string.Create(CultureInfo.InvariantCulture, $"SR-{number:0000}");
}
