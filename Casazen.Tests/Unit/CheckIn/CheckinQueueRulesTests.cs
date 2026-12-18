using Casazen.Core.CheckIn.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.CheckIn;

public class CheckinQueueRulesTests
{
    private static readonly DateTime Arrival = new(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 10);

    private static StayJourneyEntry Entry(
        StayCheckInFact checkIn = StayCheckInFact.Sent,
        StayIdentityFact identity = StayIdentityFact.NotStarted,
        bool arrived = false,
        bool cancelled = false,
        DateTime? now = null,
        string code = "AAAAA-00001")
    {
        var id = Guid.NewGuid();
        var facts = new StayJourneyFacts(id, Arrival, Arrival.AddDays(3), false, 0m, 0m, false, "EUR", checkIn, 2, 1, true, identity,
            StayAlloggiatiFact.Scheduled, false, false, arrived, false, false, StayCleaningFact.None, null);
        var header = new StayBookingHeader(id, code, "Ospite TEST", Guid.NewGuid(), "Casa TEST", "TST", "Europe/Rome", DateOnly.FromDateTime(Arrival),
            DateOnly.FromDateTime(Arrival.AddDays(3)), Arrival, 2, 1, cancelled, null, null, null);
        return new StayJourneyEntry(header, StayJourneyRules.Compute(facts, StayJourneyPolicy.Default, now ?? Arrival.AddDays(-10)));
    }

    [Fact]
    public void FilterOf_AnIdentityCase_IsToVerify_EvenInsideTheBlockWindow()
    {
        var entry = Entry(StayCheckInFact.Completed, StayIdentityFact.AwaitingOperator, now: Arrival.AddHours(-2));

        Assert.Equal(StayStepState.Blocked, entry.Journey.Step(StayStepKeys.Identity)!.State);
        Assert.Equal(CheckinQueueFilter.ToVerify, CheckinQueueRules.FilterOf(entry, Today));
        Assert.Equal(Arrival, CheckinQueueRules.DecideByOf(entry.Journey, CheckinQueueFilter.ToVerify));
    }

    [Theory]
    [InlineData(StayCheckInFact.NotSent, StayIdentityFact.NotStarted)]
    [InlineData(StayCheckInFact.Sent, StayIdentityFact.NotStarted)]
    [InlineData(StayCheckInFact.Completed, StayIdentityFact.AwaitingPhoto)]
    [InlineData(StayCheckInFact.Completed, StayIdentityFact.NotStarted)]
    public void FilterOf_WhatTheGuestStillOwes_IsAwaitingGuest(StayCheckInFact checkIn, StayIdentityFact identity)
    {
        Assert.Equal(CheckinQueueFilter.AwaitingGuest, CheckinQueueRules.FilterOf(Entry(checkIn, identity), Today));
    }

    [Fact]
    public void FilterOf_CheckInAndIdentityDone_IsReady_AndArrivedOrCancelledIsClosed()
    {
        Assert.Equal(CheckinQueueFilter.Ready, CheckinQueueRules.FilterOf(Entry(StayCheckInFact.Completed, StayIdentityFact.Approved), Today));
        Assert.Equal(CheckinQueueFilter.Closed, CheckinQueueRules.FilterOf(Entry(arrived: true), Today));
        Assert.Equal(CheckinQueueFilter.Closed, CheckinQueueRules.FilterOf(Entry(cancelled: true), Today));
        Assert.Equal(CheckinQueueFilter.Closed, CheckinQueueRules.FilterOf(Entry(), DateOnly.FromDateTime(Arrival.AddDays(4))));
    }

    [Fact]
    public void StepsOf_KeepsOnlyTheStepsOfTheQueue_InTheirOrder()
    {
        var steps = CheckinQueueRules.StepsOf(Entry().Journey);

        Assert.Equal([StayStepKeys.CheckIn, StayStepKeys.Identity, StayStepKeys.Alloggiati], steps.Select(s => s.Key));
    }

    [Fact]
    public void Page_CountsEveryBucket_AndPagesTheChosenOne()
    {
        var items = new[]
        {
            Item(Entry(StayCheckInFact.Completed, StayIdentityFact.AwaitingOperator, code: "BBBBB-00002")),
            Item(Entry(StayCheckInFact.Completed, StayIdentityFact.Rejected, code: "AAAAA-00001")),
            Item(Entry()),
            Item(Entry(StayCheckInFact.Completed, StayIdentityFact.Approved)),
            Item(Entry(cancelled: true)),
        };

        var first = CheckinQueueRules.Page(items, CheckinQueueFilter.ToVerify, 1, 1);
        var second = CheckinQueueRules.Page(items, CheckinQueueFilter.ToVerify, 2, 1);

        Assert.Equal(new CheckinQueueCounts(2, 1, 1, 1), first.Counts);
        Assert.Equal(2, first.TotalCount);
        Assert.Equal("AAAAA-00001", Assert.Single(first.Items).Booking.BookingCode);
        Assert.Equal("BBBBB-00002", Assert.Single(second.Items).Booking.BookingCode);
    }

    [Theory]
    [InlineData(VerificationReasons.Checks.Similarity, VerificationReasons.Results.BetweenThresholds, CheckinCaseReasons.FaceMatchBelowThreshold)]
    [InlineData(VerificationReasons.Checks.DocumentValidity, VerificationReasons.Results.Expired, CheckinCaseReasons.DocumentExpired)]
    [InlineData(VerificationReasons.Checks.Quality, VerificationReasons.Results.Failed, CheckinCaseReasons.DocumentUnreadable)]
    [InlineData(VerificationReasons.Checks.MrzConsistency, VerificationReasons.Results.Unreadable, CheckinCaseReasons.DocumentUnreadable)]
    [InlineData(VerificationReasons.Checks.Liveness, VerificationReasons.Results.Failed, CheckinCaseReasons.LivenessFailed)]
    [InlineData(VerificationReasons.Checks.BookingConsistency, VerificationReasons.Results.BookingMismatch, CheckinCaseReasons.Other)]
    public void CaseReason_IsTheFirstCheckThatDidNotPass(string check, string result, string expected)
    {
        var reasons = new[]
        {
            new VerificationReason(VerificationReasons.Checks.Processing, VerificationReasons.Results.Passed),
            new VerificationReason(VerificationReasons.Checks.ObservationMode, VerificationReasons.Results.NotApplicable),
            new VerificationReason(check, result, 0.41, 0.6),
            new VerificationReason(VerificationReasons.Checks.Liveness, VerificationReasons.Results.Failed),
        };

        Assert.Equal(expected, CheckinCaseReasons.Of(reasons));
        Assert.Null(CheckinCaseReasons.Of([new VerificationReason(VerificationReasons.Checks.Similarity, VerificationReasons.Results.Passed)]));
    }

    [Fact]
    public void Events_FollowTheJourney()
    {
        var identity = Entry(StayCheckInFact.Completed, StayIdentityFact.AwaitingOperator, now: Arrival.AddHours(-2)).Journey;
        var incomplete = Entry(StayCheckInFact.Sent, now: Arrival.AddHours(-30)).Journey;
        var far = Entry(StayCheckInFact.Sent).Journey;

        Assert.Equal([CheckinQueueEvents.IdentityToVerify], CheckinQueueEvents.Due(identity));
        Assert.Equal([CheckinQueueEvents.Incomplete48h], CheckinQueueEvents.Due(incomplete));
        Assert.Empty(CheckinQueueEvents.Due(far));
        Assert.Equal(NotificationEventType.IdentityToVerify, CheckinQueueEvents.PreferenceOf(CheckinQueueEvents.IdentityToVerify));
        Assert.Equal(NotificationEventType.CheckInIncompleteBeforeArrival, CheckinQueueEvents.PreferenceOf(CheckinQueueEvents.Incomplete48h));
    }

    [Fact]
    public void Notifications_DefaultToPushBellAndEmail_AndTheRoutesOpenTheApp()
    {
        var bookingId = Guid.Parse("3f2504e0-4f89-41d3-9a0c-0305e82c3301");
        const NotificationChannels expected = NotificationChannels.MobilePush | NotificationChannels.CounterOnly | NotificationChannels.Email;

        Assert.Equal(expected, NotificationPreferenceRules.DefaultChannelsOf(NotificationEventType.IdentityToVerify));
        Assert.Equal(expected, NotificationPreferenceRules.DefaultChannelsOf(NotificationEventType.CheckInIncompleteBeforeArrival));
        Assert.Equal("/bookings/3f2504e0-4f89-41d3-9a0c-0305e82c3301?step=identity", PushRoutes.BookingIdentityStep(bookingId));
        Assert.Equal("/checkin-queue?booking=3f2504e0-4f89-41d3-9a0c-0305e82c3301", PushRoutes.CheckinQueueBooking(bookingId));
        Assert.True(PushRoutes.IsAppRoute(PushRoutes.BookingIdentityStep(bookingId)));
        Assert.True(PushRoutes.IsAppRoute(PushRoutes.CheckinQueueBooking(bookingId)));
        Assert.False(PushRoutes.IsAppRoute("/checkin-queue?booking=42"));
        Assert.False(PushRoutes.IsAppRoute("/bookings/3f2504e0-4f89-41d3-9a0c-0305e82c3301?step=other"));
    }

    private static CheckinQueueItem Item(StayJourneyEntry entry)
    {
        var filter = CheckinQueueRules.FilterOf(entry, Today);
        return new CheckinQueueItem(entry.Booking, entry.Journey, filter, CheckinQueueRules.DecideByOf(entry.Journey, filter), null);
    }
}
