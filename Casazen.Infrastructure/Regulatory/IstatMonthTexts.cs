using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Regulatory;

/// <summary>
/// Why the ISTAT report of a month is left to a person and what to do: IstatMonthTexts.resx (Italian) and .en.resx (English), with the same keys. Numbers and dates only, never who the
/// guests are.
/// </summary>
public static partial class IstatMonthTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Regulatory.IstatMonthTexts";

    private const string CodePrefix = "istat.";

    private static readonly string[] Explained =
        [IstatMonthCodes.NoRoute, IstatMonthCodes.DataIncomplete, IstatMonthCodes.SentToCheck, IstatMonthCodes.Declined, IstatMonthCodes.SiteStopped, IstatMonthCodes.Changed, IstatMonthCodes.MonthOver];

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(IstatMonthTexts).Assembly);

    /// <summary>What a person reads in the activity: the reason always, then what fits in it.</summary>
    public static string Of(IstatMonthLeft left, DateOnly today, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(culture);

        var plan = left.Plan;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["month"] = plan.Month.ToString("MMMM yyyy", culture),
            ["stays"] = plan.StaysToComplete.ToString(culture),
            ["arrivals"] = plan.Totals.Arrivals.ToString(culture),
            ["departures"] = plan.Totals.Departures.ToString(culture),
            ["nights"] = plan.Totals.Nights.ToString(culture),
            ["site"] = plan.RegionSite ?? string.Empty,
            ["due"] = plan.DueAt is { } due ? RomeCalendar.DateInRome(due).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : string.Empty,
        };

        // What already left and does not add up has its own words, which also say what to do.
        if (left.Code == IstatMonthCodes.SentToCheck && plan.Problem is { } problem)
            return ComplianceReviewTexts.Of(problem, today, culture);

        List<string?> parts = [Say($"Left_{(Explained.Contains(left.Code) ? left.Code : IstatMonthCodes.Left)[CodePrefix.Length..]}")];
        switch (left.Code)
        {
            case IstatMonthCodes.NoRoute:
                parts.AddRange(Why(plan, culture));
                break;
            case IstatMonthCodes.SiteStopped:
                parts.Add(left.SiteReason);
                break;
            case IstatMonthCodes.MonthOver when plan.StaysToComplete > 0:
                parts.Add(Say("StaysToComplete"));
                break;
        }

        if (left.Code != IstatMonthCodes.DataIncomplete)
        {
            parts.Add(Say("Numbers"));
            parts.Add(Say(plan.Route == IstatRoute.Direct ? "SendFromPage" : plan.RegionSite is null ? "SendByHand" : "SendByHandAt"));
            parts.Add(Say("File"));
        }

        if (plan.DueAt is not null)
            parts.Add(Say("Due"));

        var text = parts[0]!;
        foreach (var part in parts.Skip(1).Where(part => !string.IsNullOrWhiteSpace(part) && text.Length + 1 + part!.Length <= TodoLimits.ReasonMaxLength))
            text = $"{text} {part}";
        return text;

        string Say(string key) => Fact().Replace(Get(key, culture), match => facts[match.Groups[1].Value]);
    }

    /// <summary>Why neither the direct link nor the site can send the month, one sentence each. Where CasaZen does not work on sites at all, nobody has to hear of them.</summary>
    public static IEnumerable<string> Why(IstatMonthPlan plan, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new[] { plan.DirectBlock, plan.SiteBlock }.OfType<string>().Where(code => code != IstatBlockCodes.SiteOff).Select(code => Get($"Block_{code}", culture));
    }

    public static string Get(string key, CultureInfo culture) =>
        Resources.GetString(key, culture) ?? throw new MissingManifestResourceException($"No text for '{key}' in {ResourceName}.");

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Fact();
}
