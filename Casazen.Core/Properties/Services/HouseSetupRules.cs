namespace Casazen.Core.Properties.Services;

public enum HouseSetupWay
{
    /// <summary>A person says it and it is saved in the conversation.</summary>
    Say,

    /// <summary>It is a file, a secret or a choice of a page: the person does it there.</summary>
    Page,

    /// <summary>The house is ready to go on the portals with the channel manager.</summary>
    Publish,
}

public sealed record HouseSetupStep(string Code, HouseSetupWay Way, string Page);

/// <summary>
/// What a house still needs, in the order it is asked: first what identifies it by law, then what describes it, then what has to be uploaded or is secret, at the end the
/// activation and the portals. The house itself remembers where the work was left.
/// </summary>
public static class HouseSetupRules
{
    public const string Activation = "activation";

    public const string Channel = "channel_connected";

    private static readonly (string Code, HouseSetupWay Way, string Page)[] Order =
    [
        ("name", HouseSetupWay.Page, "/edit"),
        ("address", HouseSetupWay.Page, "/edit"),
        ("cin", HouseSetupWay.Say, "?tab=cin"),
        ("max_guests", HouseSetupWay.Say, ""),
        ("rooms", HouseSetupWay.Say, ""),
        ("amenities", HouseSetupWay.Say, ""),
        ("description", HouseSetupWay.Say, ""),
        ("nightly_rate", HouseSetupWay.Say, "/pricing"),
        ("photos_min_5", HouseSetupWay.Page, ""),
        ("short_code", HouseSetupWay.Page, "/edit"),
        ("access_fields", HouseSetupWay.Page, ""),
        ("alloggiati_credentials", HouseSetupWay.Page, "?tab=documents"),
        ("cleaning_setup", HouseSetupWay.Page, ""),
    ];

    public static IReadOnlyList<HouseSetupStep> Of(PropertyCompletenessReport report, bool active, bool canPublish)
    {
        ArgumentNullException.ThrowIfNull(report);

        var missing = report.Sections.Where(section => section.Status == PropertySectionStatus.ToComplete).SelectMany(section => section.Missing).ToHashSet(StringComparer.Ordinal);
        var steps = Order.Where(step => missing.Remove(step.Code)).Select(step => Step(report.PropertyId, step.Code, step.Way, step.Page)).ToList();
        var channel = missing.Remove(Channel);

        // What a later version of the checks adds is not lost: the page has it.
        steps.AddRange(missing.Order(StringComparer.Ordinal).Select(code => Step(report.PropertyId, code, HouseSetupWay.Page, string.Empty)));
        if (!active)
            steps.Add(Step(report.PropertyId, Activation, HouseSetupWay.Page, "/activation"));
        if (channel)
            steps.Add(Step(report.PropertyId, Channel, canPublish ? HouseSetupWay.Publish : HouseSetupWay.Page, "?tab=ical"));
        return steps;
    }

    public static string PageOf(Guid propertyId) => $"/app/short-rent/properties/{propertyId:D}";

    private static HouseSetupStep Step(Guid propertyId, string code, HouseSetupWay way, string page) => new(code, way, PageOf(propertyId) + page);
}
