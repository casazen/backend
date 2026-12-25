using Casazen.Core.Regulatory;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public sealed class AlloggiatiLedgerTests
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static readonly DateOnly Today = Monday.AddDays(7);
    private readonly Dictionary<DateOnly, AlloggiatiReceiptReading> _receipts = [];

    private static LedgerStay Stay(int day, int guests, LedgerSend send = LedgerSend.Sent, int? sentOn = null) =>
        new(Guid.NewGuid(), Monday.AddDays(day), guests, send, sentOn is { } on ? Monday.AddDays(on) : null);

    private AlloggiatiLedgerTests Receipt(int day, int count)
    {
        _receipts[Monday.AddDays(day)] = AlloggiatiReceiptReading.Of(count);
        return this;
    }

    private LedgerResult Settle(params LedgerStay[] stays) => AlloggiatiLedger.Settle(stays, day => _receipts.GetValueOrDefault(day), Today);

    [Fact]
    public void Settle_OneReceiptProvesAllTheStaysOfItsDay()
    {
        LedgerStay a = Stay(0, 2), b = Stay(0, 3), c = Stay(0, 1);

        var result = Receipt(0, 6).Settle(a, b, c);

        Assert.Empty(result.Issues);
        Assert.All(new[] { a, b, c }, s => Assert.Equal(Monday, result.Matched[s.Id]));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(0)]
    public void Settle_ANumberThatDoesNotAddUpProvesNothing(int found)
    {
        LedgerStay a = Stay(0, 2), b = Stay(0, 3);

        var result = Receipt(0, found).Settle(a, b);

        Assert.Empty(result.Matched);
        Assert.Equal(new[] { a.Id, b.Id }.Order(), result.Issues.SelectMany(i => i.StayIds).Order());
    }

    [Fact]
    public void Settle_AStaySentTheDayAfterIsFoundInTheNextReceipt()
    {
        LedgerStay sameDay = Stay(0, 2), late = Stay(0, 3), next = Stay(1, 1);

        var result = Receipt(0, 2).Receipt(1, 4).Settle(sameDay, late, next);

        Assert.Empty(result.Issues);
        Assert.Equal(Monday, result.Matched[sameDay.Id]);
        Assert.Equal(Monday.AddDays(1), result.Matched[late.Id]);
        Assert.Equal(Monday.AddDays(1), result.Matched[next.Id]);
    }

    [Fact]
    public void Settle_TwoStaysOfTheSameSizeAreProvenTogetherWithoutSayingWhichDay()
    {
        LedgerStay a = Stay(0, 2), b = Stay(0, 2);

        var result = Receipt(0, 2).Receipt(1, 2).Settle(a, b);

        Assert.Empty(result.Issues);
        Assert.Null(result.Matched[a.Id]);
        Assert.Null(result.Matched[b.Id]);
    }

    [Fact]
    public void Settle_AStayInNoReceiptIsTheOnlyOneReported()
    {
        LedgerStay sent = Stay(0, 2), lost = Stay(0, 3), next = Stay(1, 4);

        var result = Receipt(0, 2).Receipt(1, 4).Settle(sent, lost, next);

        var issue = Assert.Single(result.Issues);
        Assert.Equal([lost.Id], issue.StayIds);
        Assert.Equal(LedgerCodes.CountDiffers, issue.Code);
        Assert.Equal((7, (int?)4), (issue.Expected, issue.Found));
        Assert.Equal(Monday.AddDays(1), result.Matched[next.Id]);
    }

    [Fact]
    public void Settle_NumbersWithTwoReadingsAreNeverTakenForAProof()
    {
        LedgerStay first = Stay(0, 2), second = Stay(1, 2);

        // Two records on the second day: the late guests of the first stay, or those of the second one while the first was never sent.
        var result = Receipt(1, 2).Settle(first, second);

        Assert.Empty(result.Matched);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), result.Issues.SelectMany(i => i.StayIds).Order());
    }

    [Fact]
    public void Settle_TheNextReceiptSettlesTwoReadings()
    {
        LedgerStay first = Stay(0, 2), second = Stay(1, 2);

        var result = Receipt(1, 2).Receipt(2, 2).Settle(first, second);

        Assert.Empty(result.Issues);
        Assert.Equal(2, result.Matched.Count);
    }

    [Fact]
    public void Settle_ManyWaysOutOfWhichSomeTouchAnOlderStayStayOpen()
    {
        LedgerStay[] stays = [Stay(4, 2), Stay(4, 2), Stay(5, 2), Stay(5, 2), Stay(5, 2)];

        var result = Receipt(4, 2).Receipt(5, 4).Receipt(6, 0).Settle(stays);

        Assert.Empty(result.Matched);
    }

    [Fact]
    public void Settle_OneStayNeverSentDoesNotSpoilTheFollowingDays()
    {
        var stays = Enumerable.Range(0, 7).Select(day => Stay(day, 2)).ToArray();
        foreach (var day in Enumerable.Range(1, 6))
            Receipt(day, 2);

        var result = Settle(stays);

        Assert.Equal(LedgerCodes.CountOpen, Assert.Single(result.Issues).Code);
        Assert.Equal(stays.Take(4).Select(s => s.Id).Order(), result.Issues[0].StayIds.Order());
        Assert.All(stays.Skip(4), s => Assert.Equal(s.Arrival, result.Matched[s.Id]));
    }

    [Fact]
    public void Settle_AnUnreadableReceiptGoesToAPersonAndDoesNotSpoilTheDayAfter()
    {
        LedgerStay unread = Stay(0, 2), next = Stay(1, 3);
        _receipts[Monday] = AlloggiatiReceiptReading.Unreadable;

        var result = Receipt(1, 3).Settle(unread, next);

        var issue = Assert.Single(result.Issues);
        Assert.Equal((LedgerCodes.ReceiptUnreadable, (int?)null), (issue.Code, issue.Found));
        Assert.Equal([unread.Id], issue.StayIds);
        Assert.Equal(Monday.AddDays(1), result.Matched[next.Id]);
    }

    [Fact]
    public void Settle_WithoutAnyReceiptTheStayIsMissingItsOwn()
    {
        var stay = Stay(0, 2);

        var issue = Assert.Single(Settle(stay).Issues);

        Assert.Equal((LedgerCodes.ReceiptMissing, Monday, (int?)null), (issue.Code, issue.Day, issue.Found));
        Assert.Equal([stay.Id], issue.StayIds);
    }

    [Fact]
    public void Settle_WhatCasaZenSentIsLookedForOnlyOnTheDayItWasSent()
    {
        LedgerStay sent = Stay(0, 2, sentOn: 1), other = Stay(1, 2);

        var result = Receipt(1, 4).Settle(sent, other);

        Assert.Empty(result.Issues);
        Assert.Equal(Monday.AddDays(1), result.Matched[sent.Id]);
        Assert.Equal(Monday.AddDays(1), result.Matched[other.Id]);
    }

    [Fact]
    public void Settle_AStayNobodyDeclaredIsProvenWhenTheNumberNeedsIt()
    {
        LedgerStay sent = Stay(0, 2), silent = Stay(0, 3, LedgerSend.NotDeclared);

        var result = Receipt(0, 5).Settle(sent, silent);

        Assert.Empty(result.Issues);
        Assert.Equal(Monday, result.Matched[silent.Id]);
    }

    [Fact]
    public void Settle_MoreRecordsThanKnownGuestsAreReported()
    {
        var stay = Stay(0, 2);

        var issue = Assert.Single(Receipt(0, 5).Settle(stay).Issues);

        Assert.Equal((LedgerCodes.CountDiffers, 2, (int?)5), (issue.Code, issue.Expected, issue.Found));
    }

    [Theory]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, false)]
    [InlineData(4, 3, true)]
    [InlineData(5, 3, true)]
    [InlineData(2, 1, true)]
    public void Settle_AStayWithoutAnAnswerIsNeverProvenAndMayHideAnother(int found, int unknownGuests, bool proven)
    {
        LedgerStay sent = Stay(0, 2), unknown = Stay(0, unknownGuests, LedgerSend.Uncertain);

        var result = Receipt(0, found).Settle(sent, unknown);

        Assert.Equal(proven, result.Matched.ContainsKey(sent.Id));
        Assert.Equal(proven ? 0 : 1, result.Issues.Count);
        Assert.False(result.Matched.ContainsKey(unknown.Id));
    }

    [Fact]
    public void Settle_WhatThePoliceAcceptedFromCasaZenIsNotPutInDoubtByAnother()
    {
        LedgerStay accepted = Stay(0, 2, sentOn: 0), unknown = Stay(0, 2, LedgerSend.Uncertain);

        Assert.Equal(Monday, Receipt(0, 2).Settle(accepted, unknown).Matched[accepted.Id]);
    }

    [Fact]
    public void Settle_TodayWaitsForTomorrow()
    {
        LedgerStay yesterday = Stay(6, 2), today = Stay(7, 3), sentToday = Stay(6, 1, sentOn: 7);

        var result = Settle(yesterday, today, sentToday);

        Assert.Empty(result.Issues);
        Assert.Equal(new[] { yesterday.Id, today.Id, sentToday.Id }.Order(), result.Waiting.Order());
    }
}
