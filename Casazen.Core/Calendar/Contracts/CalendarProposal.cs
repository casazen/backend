using System.Globalization;
using System.Text;
using Casazen.Core.Utilities;

namespace Casazen.Core.Calendar.Contracts;

public static class CalendarProposalLimits
{
    public const int MaxHouses = 10;

    public const int MaxNights = 184;
}

public enum CalendarProposalOutcome
{
    Applied,

    AlreadyApplied,

    /// <summary>The nights moved after the proposal: nothing is written, and the proposal of now says how they are.</summary>
    Changed,

    NothingToChange,
}

/// <summary>What a yes is given to: the nights of a proposal as they were and as they would be, night by night.</summary>
public sealed record CalendarProposalMark(string Before, string After)
{
    public const string Pattern = "^[a-p]{16}-[a-p]{16}$";

    private const int Length = 16;

    public override string ToString() => $"{Before}-{After}";

    public bool Is(string proposal) => string.Equals(proposal, ToString(), StringComparison.Ordinal);

    /// <summary>The nights of now are those <paramref name="proposal"/> wanted: it was carried out, and doing it again would count a change twice.</summary>
    public bool IsWhatWasWanted(string proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return proposal.EndsWith($"-{Before}", StringComparison.Ordinal);
    }

    /// <summary>The same nights give the same mark whatever the order of the houses.</summary>
    public static CalendarProposalMark Of(IEnumerable<(Guid PropertyId, IEnumerable<(DateOnly Date, string Before, string After)> Nights)> houses)
    {
        ArgumentNullException.ThrowIfNull(houses);

        var (before, after) = (new StringBuilder(), new StringBuilder());
        foreach (var (propertyId, nights) in houses.OrderBy(house => house.PropertyId))
        {
            before.Append(propertyId.ToString("N"));
            after.Append(propertyId.ToString("N"));
            foreach (var night in nights)
            {
                before.Append(CultureInfo.InvariantCulture, $"|{night.Date:yyyyMMdd}={night.Before}");
                after.Append(CultureInfo.InvariantCulture, $"|{night.Date:yyyyMMdd}={night.After}");
            }

            before.Append('\n');
            after.Append('\n');
        }

        return new CalendarProposalMark(LetterCode.Of(before.ToString(), Length), LetterCode.Of(after.ToString(), Length));
    }
}
