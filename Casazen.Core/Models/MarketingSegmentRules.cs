using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities;

namespace Casazen.Core.Models;

public static class MarketingSegmentRules
{
    public static readonly FieldDefinition[] Fields =
    [
        .. FieldCatalog.Fields.Where(f => f.FieldId is "totalStays" or "country" or "language" or "totalSpend" or "firstStayAt" or "lastStayAt" or "propertyHistory"),
        new("tag", ConditionFieldType.Set, "field.tag", ["in", "notIn"]),
        new("stage", ConditionFieldType.Enum, "field.stage", ["in", "notIn"]),
    ];

    public static bool IsValid(Condition condition, Casazen.Core.Services.IConditionEvaluator evaluator) =>
        evaluator.ValidateCondition(condition).Count == 0 && condition.Groups.SelectMany(group => group.Rules).All(IsAllowed);

    private static bool IsAllowed(ConditionRule rule) =>
        Fields.Any(field => field.FieldId == rule.FieldId && field.Operators.Contains(rule.Operator));

    public static string[] Strings(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<string> PropertyReferences(Condition condition) =>
        (condition.Groups ?? []).Where(group => group?.Rules is not null).SelectMany(group => group.Rules)
            .Where(rule => rule is { FieldId: "propertyHistory" }).SelectMany(rule => Arguments(rule.Value)).ToList();

    public static bool NamesOnly(Condition condition, IReadOnlySet<Guid> reachable) =>
        PropertyReferences(condition).All(value => Guid.TryParse(value, out var id) && reachable.Contains(id));

    public static IEnumerable<Guid> PropertyIds(GuestCrmProfile profile) =>
        Strings(profile.PropertyIdsJson).Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);

    public static bool Matches(ConditionRule rule, GuestCrmProfile profile, DateTime today, string stage)
    {
        if (!IsAllowed(rule)) return false;
        var args = Arguments(rule.Value);
        if (args.Length == 0) return false;
        string[] values = rule.FieldId switch
        {
            "country" => [profile.Country],
            "language" => [profile.Language],
            "stage" => [stage],
            "tag" => Casazen.Core.Services.MarketingGuestCategories.EffectiveTags(profile).ToArray(),
            "propertyHistory" => Strings(profile.PropertyIdsJson),
            _ => [],
        };
        if (rule.Operator is "in" or "notIn")
        {
            bool present = values.Intersect(args, StringComparer.OrdinalIgnoreCase).Any();
            return rule.Operator == "in" ? present : !present;
        }
        if (rule.FieldId is "firstStayAt" or "lastStayAt")
        {
            DateTime date = rule.FieldId == "firstStayAt" ? profile.FirstStayAt : profile.LastStayAt;
            if (rule.Operator == "inLast") return int.TryParse(args[0], out var days) && days is >= 0 and <= 36500 && date >= today.AddDays(-days) && date <= today;
            if (!DateTimeOffset.TryParse(args[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)) return false;
            return rule.Operator switch
            {
                "before" => date < start.UtcDateTime,
                "after" => date > start.UtcDateTime,
                "between" => args.Length == 2 && DateTimeOffset.TryParse(args[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end) && date >= start.UtcDateTime && date <= end.UtcDateTime,
                _ => false,
            };
        }
        decimal value = rule.FieldId == "totalStays" ? profile.TotalStays : profile.TotalSpend;
        if (!decimal.TryParse(args[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var lower)) return false;
        return rule.Operator switch
        {
            "equals" => value == lower,
            "greaterThan" => value > lower,
            "lessThan" => value < lower,
            "between" => args.Length == 2 && decimal.TryParse(args[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var upper) && value >= lower && value <= upper,
            _ => false,
        };
    }

    // For the AI that writes to the group: who its rules select, in words, without the ids of the properties.
    public static string Describe(Condition condition) =>
        string.Join("; and ", (condition.Groups ?? []).Where(group => group?.Rules is { Count: > 0 })
            .Select(group => string.Join(group.Operator == "OR" ? " or " : " and ", group.Rules.Where(rule => rule is not null).Select(DescribeRule))));

    private static string DescribeRule(ConditionRule rule)
    {
        if (rule.FieldId == "propertyHistory")
            return rule.Operator == "notIn" ? "never stayed at some of the host's homes" : "stayed at some of the host's homes";
        var args = Arguments(rule.Value);
        var subject = rule.FieldId switch
        {
            "totalStays" => "number of stays",
            "totalSpend" => "total spent",
            "firstStayAt" => "first stay",
            "lastStayAt" => "last stay",
            "stage" => "loyalty stage",
            "tag" => "interests and tags",
            _ => rule.FieldId,
        };
        var values = string.Join(", ", args);
        var value = rule.Operator switch
        {
            "between" when args.Length == 2 => $"between {args[0]} and {args[1]}",
            "inLast" => $"in the last {values} days",
            "in" => "one of " + values,
            "notIn" => "none of " + values,
            "greaterThan" => "more than " + values,
            "lessThan" => "less than " + values,
            "before" or "after" => $"{rule.Operator} {values}",
            _ => values,
        };
        return $"{subject}: {value}";
    }

    private static string[] Arguments(object? value)
    {
        if (value == null) return [];
        var json = JsonSerializer.SerializeToElement(value);
        return json.ValueKind == JsonValueKind.Array ? json.EnumerateArray().Select(v => v.ToString()).ToArray() : [json.ToString()];
    }
}

public sealed record MarketingSegmentFacts(GuestCrmProfile Profile, DateTime Today, string Stage);
