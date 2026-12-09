using System.Globalization;
using System.Resources;
using Casazen.Core.Marketing;

namespace Casazen.Web.Resources;

public sealed class ResxMarketingSegmentNames : IMarketingSegmentNames
{
    public const string KeyPrefix = "MarketingSystemSegment_";

    private static readonly ResourceManager Manager = new(typeof(SharedResources).FullName!, typeof(SharedResources).Assembly);
    private static readonly CultureInfo ItalianCulture = CultureInfo.GetCultureInfo("it");
    private static readonly CultureInfo EnglishCulture = CultureInfo.GetCultureInfo("en");

    public string Name(string systemKey, string? propertyName, string language)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemKey);

        var culture = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? EnglishCulture : ItalianCulture;
        if (systemKey.StartsWith(MarketingSystemSegments.PropertyKeyPrefix, StringComparison.Ordinal))
        {
            var template = Manager.GetString(KeyPrefix + "property", culture) ?? "{0}";
            return string.Format(culture, template, string.IsNullOrWhiteSpace(propertyName) ? "—" : propertyName.Trim());
        }

        return Manager.GetString(KeyPrefix + systemKey, culture) ?? systemKey;
    }
}
