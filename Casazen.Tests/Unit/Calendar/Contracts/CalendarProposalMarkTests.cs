using Casazen.Core.Calendar.Contracts;
using Xunit;

namespace Casazen.Tests.Unit.Calendar.Contracts;

public class CalendarProposalMarkTests
{
    private static readonly DateOnly Monday = new(2027, 7, 5);

    [Fact]
    public void Of_TheSameNights_GiveTheSameMarkWhateverTheOrderOfTheHouses()
    {
        var (sea, lake) = (Guid.NewGuid(), Guid.NewGuid());
        (DateOnly, string, string)[] nights = [(Monday, "3", "2"), (Monday.AddDays(1), "3", "2")];

        var mark = CalendarProposalMark.Of([(sea, nights), (lake, nights)]);
        var written = CalendarProposalMark.Of([(lake, [(Monday, "2", "2"), (Monday.AddDays(1), "2", "2")]), (sea, [(Monday, "2", "2"), (Monday.AddDays(1), "2", "2")])]);

        Assert.Equal(mark, CalendarProposalMark.Of([(lake, nights), (sea, nights)]));
        Assert.Matches(CalendarProposalMark.Pattern, mark.ToString());
        Assert.True(mark.Is(mark.ToString()));
        Assert.False(mark.IsWhatWasWanted(mark.ToString()));
        Assert.True(written.IsWhatWasWanted(mark.ToString()));
        Assert.NotEqual(mark, CalendarProposalMark.Of([(sea, nights)]));
    }
}
