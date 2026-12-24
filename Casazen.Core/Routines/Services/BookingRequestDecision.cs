using Casazen.Core.Routines.Enums;

namespace Casazen.Core.Routines.Services;

public sealed record BookingRequestFacts(bool DatesFree, decimal AskedPrice, decimal? ListPrice, decimal? GuestRating);

public sealed record BookingRequestVerdict(bool AllChecksPassed, bool Recommended, string Code, IReadOnlyList<string> Reasons);

// The code decides, never the AI: the words of a guest cannot move a date, a price or a rating.
public static class BookingRequestDecision
{
    public const decimal MinimumRating = 4m;

    public const string DatesFree = "dates_free";
    public const string DatesTaken = "dates_taken";
    public const string PriceAtList = "price_at_list";
    public const string PriceBelowList = "price_below_list";
    public const string PriceUnknown = "price_unknown";
    public const string RatingGood = "rating_good";
    public const string RatingLow = "rating_low";
    public const string NoRating = "no_rating";

    public static BookingRequestVerdict Evaluate(BookingRequestFacts facts, BookingRequestCondition condition)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var dates = facts.DatesFree ? DatesFree : DatesTaken;
        var price = facts.ListPrice is not { } list ? PriceUnknown : facts.AskedPrice >= list ? PriceAtList : PriceBelowList;
        var rating = facts.GuestRating is not { } given ? NoRating : given >= MinimumRating ? RatingGood : RatingLow;
        string[] reasons = [dates, price, rating];
        var all = dates == DatesFree && price == PriceAtList && rating == RatingGood;
        var recommended = condition switch
        {
            BookingRequestCondition.AllChecks => all,
            _ => facts.DatesFree,
        };
        var code = recommended ? "would_propose" : !facts.DatesFree ? DatesTaken : price != PriceAtList ? price : rating;
        return new BookingRequestVerdict(all, recommended, code, reasons);
    }
}
