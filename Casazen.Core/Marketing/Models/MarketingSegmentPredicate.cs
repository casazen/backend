using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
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
    Func<string[], Expression<Func<GuestCrmProfile, bool>>> HasAnyTag)
{
    // Without it the fields read from the bookings and the contacts select nobody.
    public MarketingSegmentSources? Sources { get; init; }
}

/// <summary>
/// The rows the fields of the system groups read, as queries of the same context: the org's bookings that are not cancelled, its contacts but
/// those given by an erased guest, how the provider reads the trip types the host chose, and the limits of the spending bands
/// (<see cref="MarketingSpendBandLimits"/>, <c>null</c> when the org has fewer than three guests who spent).
/// </summary>
public sealed record MarketingSegmentSources(
    DateTime StayDay,
    IQueryable<Booking> Bookings,
    IQueryable<GuestContact> Contacts,
    Expression<Func<GuestCrmProfile, bool>> HasTripTypeOverride,
    Func<string[], Expression<Func<GuestCrmProfile, bool>>> TripTypeOverrideIn,
    MarketingSpendBandLimits? SpendBands)
{
    // Who is reachable and who waits for the confirmation; the default is the one of the flag turned off.
    public CrmReachability Reachability { get; init; } = CrmReachability.DoubleOptIn;
}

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
            SegmentRuleKind.Flag => parsed.Flag ? context.HasUpcoming : Not(context.HasUpcoming),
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
            _ when context.Sources is { } sources => Insight(parsed, lowered, sources),
            _ => Never,
        };
    }

    private static Expression<Func<GuestCrmProfile, bool>> Insight(ParsedSegmentRule parsed, string[] lowered, MarketingSegmentSources sources) =>
        parsed.FieldId switch
        {
            "tripType" => TripType(lowered, sources),
            "bookingChannel" => Channel(parsed.Values, sources),
            "staySeason" => Season(lowered, sources),
            "spendBand" => SpendBand(lowered, sources.SpendBands),
            "profileOrigin" => AnyOf(lowered.Select(value => Origin(value, sources))),
            "contactState" => AnyOf(lowered.Select(value => ContactState(value, sources))),
            _ => Never,
        };

    private static readonly (string Trip, Expression<Func<Booking, bool>> Party)[] Parties =
    [
        ("family", b => b.NumberOfChildren > 0),
        ("couple", b => b.NumberOfChildren <= 0 && b.NumberOfAdults == 2),
        ("group", b => b.NumberOfChildren <= 0 && b.NumberOfAdults != 2 && (b.NumberOfAdults >= 3 || b.NumberOfGuests >= 3)),
        ("single", b => b.NumberOfChildren <= 0 && b.NumberOfAdults != 2 && b.NumberOfAdults < 3 && b.NumberOfGuests < 3),
    ];

    // The same cascade as MarketingSegmentRules.TripOf, over the stays that happened; a choice of the host replaces it.
    private static Expression<Func<GuestCrmProfile, bool>> TripType(string[] lowered, MarketingSegmentSources sources)
    {
        var stays = sources.Bookings.Where(GuestMatchRules.StayOf(sources.StayDay));
        var derived = AnyBooking(stays, OrAll(Parties.Where(party => lowered.Contains(party.Trip.ToLowerInvariant())).Select(party => party.Party)));
        var chosen = And(sources.HasTripTypeOverride, sources.TripTypeOverrideIn(lowered));
        return Or(chosen, And(Not(sources.HasTripTypeOverride), derived));
    }

    private static Expression<Func<GuestCrmProfile, bool>> Channel(string[] values, MarketingSegmentSources sources) =>
        AnyBooking(sources.Bookings, OrAll(MarketingSegmentRules.Channels(values).Select(channel => (Expression<Func<Booking, bool>>)(b => b.Source == channel))));

    private static Expression<Func<GuestCrmProfile, bool>> Season(string[] lowered, MarketingSegmentSources sources)
    {
        var months = Enumerable.Range(1, 12).Where(month => lowered.Contains(MarketingGuestCategories.Season(month))).ToList();
        var stays = sources.Bookings.Where(GuestMatchRules.StayOf(sources.StayDay));
        return AnyBooking(stays, OrAll(months.Select(month => (Expression<Func<Booking, bool>>)(b => b.CheckInDate.Month == month))));
    }

    private static Expression<Func<GuestCrmProfile, bool>> SpendBand(string[] lowered, MarketingSpendBandLimits? limits)
    {
        if (limits is null) return Never;
        var lower = limits.LowerMax;
        var middle = limits.MiddleMax;
        var bands = new List<Expression<Func<GuestCrmProfile, bool>>>();
        if (lowered.Contains("lower")) bands.Add(p => p.TotalSpend > 0 && p.TotalSpend <= lower);
        if (lowered.Contains("middle")) bands.Add(p => p.TotalSpend > lower && p.TotalSpend <= middle);
        if (lowered.Contains("upper")) bands.Add(p => p.TotalSpend > middle);
        return AnyOf(bands);
    }

    private static Expression<Func<GuestCrmProfile, bool>> Origin(string value, MarketingSegmentSources sources) => value switch
    {
        "booking" => AnyBooking(sources.Bookings, _ => true),
        "imported" => Or(p => p.ImportedStays > 0, AnyContact(sources.Contacts, CrmContactRules.IsImport)),
        "welcomelead" => AnyContact(sources.Contacts, c => c.Origin == GuestContactOrigin.WelcomePage || c.ConsentSource == GuestConsentSource.WelcomePage),
        _ => Never,
    };

    // The best state of the e-mail addresses of the person, in the order of MarketingSegmentRules.ContactStates.
    private static Expression<Func<GuestCrmProfile, bool>> ContactState(string value, MarketingSegmentSources sources)
    {
        var emails = sources.Contacts.Where(c => c.Channel == GuestContactChannel.Email);
        var reachable = AnyContact(emails, sources.Reachability.MarketableEmail);
        var awaiting = AnyContact(emails.Where(c => !c.IsSuppressed), sources.Reachability.AwaitingConfirmation);
        var open = AnyContact(emails, c => !c.IsSuppressed);
        var openOwn = AnyContact(emails, c => !c.IsSuppressed && c.Origin != GuestContactOrigin.OtaForward);
        var any = AnyContact(emails, _ => true);
        return value switch
        {
            "reachable" => reachable,
            "awaitingconfirmation" => And(Not(reachable), awaiting),
            "noconsent" => And(And(Not(reachable), Not(awaiting)), openOwn),
            "otaonly" => And(open, Not(openOwn)),
            "optedout" => And(any, Not(open)),
            "noemail" => Not(any),
            _ => Never,
        };
    }

    private static Expression<Func<GuestCrmProfile, bool>> AnyBooking(IQueryable<Booking> bookings, Expression<Func<Booking, bool>>? test) =>
        test is null ? Never : AnyOwned(bookings, (p, b) => b.Guest.GuestCrmProfileId == p.Id, test);

    private static Expression<Func<GuestCrmProfile, bool>> AnyContact(IQueryable<GuestContact> contacts, Expression<Func<GuestContact, bool>> test) =>
        AnyOwned(contacts, (p, c) => c.GuestCrmProfileId == p.Id, test);

    private static Expression<Func<GuestCrmProfile, bool>> AnyOwned<T>(
        IQueryable<T> rows,
        Expression<Func<GuestCrmProfile, T, bool>> owner,
        Expression<Func<T, bool>> test)
    {
        var profile = Expression.Parameter(typeof(GuestCrmProfile), "p");
        var row = Expression.Parameter(typeof(T), "row");
        var owned = new ParameterReplacer(owner.Parameters[1], row).Visit(new ParameterReplacer(owner.Parameters[0], profile).Visit(owner.Body)!)!;
        var tested = new ParameterReplacer(test.Parameters[0], row).Visit(test.Body)!;
        var inner = Expression.Lambda<Func<T, bool>>(Expression.AndAlso(owned, tested), row);
        var any = Expression.Call(typeof(Queryable), nameof(Queryable.Any), [typeof(T)], rows.Expression, Expression.Quote(inner));
        return Expression.Lambda<Func<GuestCrmProfile, bool>>(any, profile);
    }

    // null for an empty list: the rule then selects nobody instead of every booking.
    private static Expression<Func<T, bool>>? OrAll<T>(IEnumerable<Expression<Func<T, bool>>> tests)
    {
        Expression<Func<T, bool>>? all = null;
        foreach (var test in tests)
        {
            if (all is null)
            {
                all = test;
                continue;
            }

            var body = new ParameterReplacer(test.Parameters[0], all.Parameters[0]).Visit(test.Body)!;
            all = Expression.Lambda<Func<T, bool>>(Expression.OrElse(all.Body, body), all.Parameters);
        }

        return all;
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
