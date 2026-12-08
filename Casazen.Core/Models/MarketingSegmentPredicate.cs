using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Models;

/// <summary>
/// What the predicate of a group needs besides the rules: the day the rules are read on (the instant, as <see cref="MarketingSegmentRules.Matches"/>
/// reads it), the loyalty thresholds of the org, whether a profile has a stay to come, and how a provider looks for tags.
/// </summary>
public sealed record MarketingSegmentContext(
    DateTime Today,
    int LoyalStays,
    int LostMonths,
    Expression<Func<GuestCrmProfile, bool>> HasUpcoming,
    Func<string[], Expression<Func<GuestCrmProfile, bool>>> HasAnyTag);

/// <summary>
/// The rules of a group as one predicate the database runs, so that an audience is counted and chosen without reading every profile. It must
/// select exactly the profiles <see cref="MarketingSegmentRules.Matches"/> selects: both read the rule through
/// <see cref="MarketingSegmentRules.TryParse"/>, and the in-memory matching stays the reference the tests compare it with.
/// </summary>
public static class MarketingSegmentPredicate
{
    public static readonly string[] Stages = ["upcoming", MarketingGuestCategories.NoStay, "lost", "loyal", "returning", "first"];

    private static readonly Expression<Func<GuestCrmProfile, bool>> Always = _ => true;

    private static readonly Expression<Func<GuestCrmProfile, bool>> Never = _ => false;

    public static Expression<Func<GuestCrmProfile, bool>> Build(Condition condition, MarketingSegmentContext context)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(context);

        return (condition.Groups ?? []).Aggregate(Always, (all, group) => And(all, Group(group, context)));
    }

    private static Expression<Func<GuestCrmProfile, bool>> Group(ConditionGroup group, MarketingSegmentContext context)
    {
        var rules = (group.Rules ?? []).Select(rule => Rule(rule, context)).ToList();
        if (rules.Count == 0) return Always;
        return group.Operator == "OR" ? rules.Aggregate(Or) : rules.Aggregate(And);
    }

    private static Expression<Func<GuestCrmProfile, bool>> Rule(ConditionRule rule, MarketingSegmentContext context)
    {
        if (MarketingSegmentRules.TryParse(rule) is not { } parsed) return Never;
        return parsed.Kind switch
        {
            SegmentRuleKind.Set => parsed.Operator == "in" ? InSet(parsed, context) : Not(InSet(parsed, context)),
            SegmentRuleKind.Date => Date(parsed, context.Today),
            _ => Number(parsed),
        };
    }

    private static Expression<Func<GuestCrmProfile, bool>> InSet(ParsedSegmentRule parsed, MarketingSegmentContext context)
    {
        var lowered = parsed.Values.Select(value => value.ToLowerInvariant()).Distinct().ToArray();
        return parsed.FieldId switch
        {
            "country" => p => lowered.Contains(p.Country.ToLower()),
            "language" => p => lowered.Contains(p.Language.ToLower()),
            "tag" => context.HasAnyTag(parsed.Values),
            "stage" => AnyOf(Stages.Where(stage => parsed.Values.Contains(stage, StringComparer.OrdinalIgnoreCase)).Select(stage => Stage(stage, context))),
            "propertyHistory" => AnyOf(PropertyNeedles(parsed.Values).Select(needle => (Expression<Func<GuestCrmProfile, bool>>)(p => p.PropertyIdsJson.Contains(needle)))),
            _ => Never,
        };
    }

    public static Expression<Func<GuestCrmProfile, bool>> InAnyProperty(IEnumerable<Guid> propertyIds) =>
        AnyOf(propertyIds.Distinct().Select(id => "\"" + id.ToString("D") + "\"")
            .Select(needle => (Expression<Func<GuestCrmProfile, bool>>)(p => p.PropertyIdsJson.Contains(needle))));

    // The history holds the ids as the serializer writes them, in the lower-case form with dashes: only an argument in that form, whatever its
    // case, names one of them; any other spelling of an id matched nothing in memory and matches nothing here.
    private static IEnumerable<string> PropertyNeedles(IEnumerable<string> values) =>
        values.Select(value => Guid.TryParseExact(value, "D", out var id) && string.Equals(id.ToString("D"), value, StringComparison.OrdinalIgnoreCase)
                ? "\"" + id.ToString("D") + "\""
                : null)
            .OfType<string>()
            .Distinct();

    // The same cascade as MarketingGuestCategories.Loyalty: no stay, lost (last stay on or before the cutoff day), loyal, returning, first.
    private static Expression<Func<GuestCrmProfile, bool>> Stage(string stage, MarketingSegmentContext context)
    {
        var lostBefore = context.Today.Date.AddMonths(-context.LostMonths).AddDays(1);
        var loyal = context.LoyalStays;
        Expression<Func<GuestCrmProfile, bool>> none = p => p.TotalStays == 0;
        Expression<Func<GuestCrmProfile, bool>> lost = p => p.TotalStays != 0 && p.LastStayAt < lostBefore;
        Expression<Func<GuestCrmProfile, bool>> kept = p => p.TotalStays != 0 && !(p.LastStayAt < lostBefore);
        return stage switch
        {
            "upcoming" => And(none, context.HasUpcoming),
            MarketingGuestCategories.NoStay => And(none, Not(context.HasUpcoming)),
            "lost" => lost,
            "loyal" => And(kept, p => p.TotalStays >= loyal),
            "returning" => And(kept, p => p.TotalStays < loyal && p.TotalStays > 1),
            "first" => And(kept, p => p.TotalStays < loyal && p.TotalStays <= 1),
            _ => Never,
        };
    }

    // A profile with no stay holds a placeholder date: a rule on the first or the last stay states a fact about a stay.
    private static Expression<Func<GuestCrmProfile, bool>> Date(ParsedSegmentRule parsed, DateTime today)
    {
        var from = parsed.Operator == "inLast" ? today.AddDays(-parsed.Days) : parsed.From;
        var to = parsed.Operator == "inLast" ? today : parsed.To;
        var first = parsed.FieldId == "firstStayAt";
        return parsed.Operator switch
        {
            "before" => first ? p => p.TotalStays > 0 && p.FirstStayAt < from : p => p.TotalStays > 0 && p.LastStayAt < from,
            "after" => first ? p => p.TotalStays > 0 && p.FirstStayAt > from : p => p.TotalStays > 0 && p.LastStayAt > from,
            "between" or "inLast" => first
                ? p => p.TotalStays > 0 && p.FirstStayAt >= from && p.FirstStayAt <= to
                : p => p.TotalStays > 0 && p.LastStayAt >= from && p.LastStayAt <= to,
            _ => Never,
        };
    }

    private static Expression<Func<GuestCrmProfile, bool>> Number(ParsedSegmentRule parsed)
    {
        var low = parsed.Low;
        var high = parsed.High;
        Expression<Func<GuestCrmProfile, decimal>> value = parsed.FieldId == "totalStays" ? p => (decimal)p.TotalStays : p => p.TotalSpend;
        Expression<Func<decimal, bool>> test = parsed.Operator switch
        {
            "equals" => v => v == low,
            "greaterThan" => v => v > low,
            "lessThan" => v => v < low,
            "between" => v => v >= low && v <= high,
            _ => v => false,
        };
        var body = new ParameterReplacer(test.Parameters[0], value.Body).Visit(test.Body)!;
        return Expression.Lambda<Func<GuestCrmProfile, bool>>(body, value.Parameters);
    }

    private static Expression<Func<GuestCrmProfile, bool>> AnyOf(IEnumerable<Expression<Func<GuestCrmProfile, bool>>> predicates)
    {
        var list = predicates.ToList();
        return list.Count == 0 ? Never : list.Aggregate(Or);
    }

    private static Expression<Func<GuestCrmProfile, bool>> And(Expression<Func<GuestCrmProfile, bool>> left, Expression<Func<GuestCrmProfile, bool>> right) =>
        ReferenceEquals(left, Always) ? right : Join(left, right, Expression.AndAlso);

    private static Expression<Func<GuestCrmProfile, bool>> Or(Expression<Func<GuestCrmProfile, bool>> left, Expression<Func<GuestCrmProfile, bool>> right) =>
        Join(left, right, Expression.OrElse);

    private static Expression<Func<GuestCrmProfile, bool>> Not(Expression<Func<GuestCrmProfile, bool>> predicate) =>
        Expression.Lambda<Func<GuestCrmProfile, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    private static Expression<Func<GuestCrmProfile, bool>> Join(
        Expression<Func<GuestCrmProfile, bool>> left,
        Expression<Func<GuestCrmProfile, bool>> right,
        Func<Expression, Expression, BinaryExpression> combine)
    {
        var profile = left.Parameters[0];
        var rightBody = new ParameterReplacer(right.Parameters[0], profile).Visit(right.Body)!;
        return Expression.Lambda<Func<GuestCrmProfile, bool>>(combine(left.Body, rightBody), profile);
    }

    private sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
