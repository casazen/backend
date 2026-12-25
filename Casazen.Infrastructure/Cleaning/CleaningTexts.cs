using System.Globalization;
using System.Resources;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Infrastructure.Cleaning;

/// <summary>What CasaZen writes by itself about a cleaning, to a guest or to a supplier: CleaningTexts.resx (Italian) and .en.resx (English), with the same keys.</summary>
public static class CleaningTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Cleaning.CleaningTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(CleaningTexts).Assembly);

    public static string HouseNotice(HouseNotice notice, string time, string? language) => string.Format(CultureInfo.InvariantCulture, Get($"HouseNotice{notice}", language), time);

    public static string GivenToAnotherSupplier(string? language) => Get("GivenToAnotherSupplier", language);

    private static string Get(string key, string? language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it"))
        ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
}
