using System.Text.RegularExpressions;

namespace Casazen.Core.Properties.Services;

public static partial class PropertyPlannerIdentity
{
    public const int ShortCodeMinLength = 2;

    public const int ShortCodeMaxLength = 4;

    public const int PlannerNameMaxLength = 24;

    public const string ShortCodeIndexName = "UIX_Properties_OrgId_ShortCode";

    public const string ShortCodeInvalidCode = "property_short_code_invalid";

    public const string ShortCodeTakenCode = "property_short_code_taken";

    public const string PlannerNameTooLongCode = "property_planner_name_too_long";

    public const string GroupNotFoundCode = "property_group_not_found";

    public const string GroupInvalidCode = "property_group_invalid";

    public const string GroupNameTakenCode = "property_group_name_taken";

    public static string? NormalizeShortCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim().ToUpperInvariant();
    }

    public static bool IsValidShortCode(string? normalized) =>
        normalized is null || ShortCodePattern().IsMatch(normalized);

    public static string? NormalizePlannerName(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static bool IsValidPlannerName(string? normalized) =>
        normalized is null || normalized.Length <= PlannerNameMaxLength;

    public static string? NormalizeColor(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    public static bool IsValidColor(string? normalized) =>
        normalized is not null && ColorPattern().IsMatch(normalized);

    // The name on the planner falls back to the property's own name, so every row has a label.
    public static string DisplayName(string name, string? plannerName) =>
        string.IsNullOrWhiteSpace(plannerName) ? name : plannerName;

    [GeneratedRegex("^[A-Z0-9]{2,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShortCodePattern();

    [GeneratedRegex("^#[0-9A-F]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorPattern();
}
