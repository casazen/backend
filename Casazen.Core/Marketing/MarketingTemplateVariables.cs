using System.Text.RegularExpressions;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Marketing;

public sealed record MarketingTemplateContent(string Subject = "", string Preheader = "", string Headline = "", string Body = "",
    string CallToAction = "")
{
    public IEnumerable<string> Texts => [Subject, Preheader, Headline, Body, CallToAction];
}

// A campaign body is the same for every recipient, so a template knows no guest: its variables are facts of the home or of the org, filled by
// the server, and the facts of an offer or an event, written by the host, because the AI and the templates never invent a discount or a date.
public static partial class MarketingTemplateVariables
{
    public const string PropertyName = "property_name";
    public const string HostName = "host_name";
    public const string City = "city";
    public const string Discount = "discount";
    public const string OfferPeriod = "offer_period";
    public const string MinNights = "min_nights";
    public const string EventName = "event_name";
    public const string EventDate = "event_date";

    public const string UnknownCode = "marketing_template_variable_unknown";
    public const string MissingCode = "marketing_template_variable_missing";
    public const string InvalidCode = "marketing_template_variable_invalid";
    public const int ValueMax = 80;
    public const int MinNightsMax = 60;

    public static readonly IReadOnlyList<string> Automatic = [PropertyName, HostName, City];

    public static readonly IReadOnlyList<string> HostInputs = [Discount, OfferPeriod, MinNights, EventName, EventDate];

    public static readonly IReadOnlyList<string> All = [.. Automatic, .. HostInputs];

    public static IReadOnlyList<string> Used(IEnumerable<string> texts)
    {
        var used = texts.SelectMany(text => Placeholder().Matches(text ?? string.Empty).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(used.Contains), .. used.Where(name => !All.Contains(name)).Order(StringComparer.Ordinal)];
    }

    public static IReadOnlyList<string> InputsOf(MarketingTemplateContent content) =>
        Used(content.Texts).Where(HostInputs.Contains).ToList();

    public static bool HasUnknown(MarketingTemplateContent content) => Used(content.Texts).Any(name => !All.Contains(name));

    // A host's value is a short fact on one line: it goes in the subject too, and it may never open a new placeholder.
    public static string? CheckValue(string name, string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0) return MissingCode;
        if (text.Length > ValueMax || text.Contains('\n') || text.Contains('\r') || text.Contains("{{", StringComparison.Ordinal) ||
            text.Contains("}}", StringComparison.Ordinal))
            return InvalidCode;
        if (name == MinNights && (!int.TryParse(text, out var nights) || nights < 1 || nights > MinNightsMax)) return InvalidCode;
        return null;
    }

    // One pass, so a value that looks like a placeholder is never filled again.
    public static string Render(string text, IReadOnlyDictionary<string, string> values, Func<string, string>? missing = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Placeholder().Replace(text ?? string.Empty, match =>
        {
            var name = match.Groups[1].Value;
            if (!All.Contains(name)) throw new DomainRuleException(UnknownCode, UnknownCode);
            if (values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)) return value.Trim();
            return missing?.Invoke(name) ?? throw new DomainRuleException(MissingCode, MissingCode);
        });
    }

    public static MarketingTemplateContent Render(MarketingTemplateContent content, IReadOnlyDictionary<string, string> values,
        Func<string, string>? missing = null) => new(
        Render(content.Subject, values, missing),
        Render(content.Preheader, values, missing),
        Render(content.Headline, values, missing),
        Render(content.Body, values, missing),
        Render(content.CallToAction, values, missing));

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Placeholder();
}
