using Casazen.Core.Entities.Enums;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Enums;
using Xunit;

namespace Casazen.Tests.Unit.SupplierPayments;

public class ServiceDisputeAiRulesTests
{
    private static readonly DateTime Opened = new(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Close = TimeSpan.FromHours(24);
    private static readonly ServiceDisputeAiPolicy Auto = new(true, 90, 3_000);
    private static readonly ServiceDisputeAiFacts Replied = new(ServiceDisputeReason.Incomplete, NoShow: false, SupplierReplied: true, RefundableCents: 6_000, Opened);

    private static ServiceDisputeAiAssessment ForSupplier(int confidence = 95) =>
        new(ServiceDisputeStatus.ResolvedForSupplier, null, confidence, ["ok"]);

    private static ServiceDisputeAiAssessment ForCustomer(int refund, int confidence = 95) =>
        new(ServiceDisputeStatus.ResolvedForCustomer, refund, confidence, ["ok"]);

    private static ServiceDisputeAiHold Hold(
        ServiceDisputeAiAssessment assessment,
        ServiceDisputeAiPolicy? policy = null,
        ServiceDisputeAiFacts? facts = null,
        DateTime? now = null) =>
        ServiceDisputeAiRules.Hold(policy ?? Auto, assessment, facts ?? Replied, Close, now ?? Opened.AddHours(7));

    [Fact]
    public void Hold_AConfidentDecisionOnARepliedDispute_AppliesAlone()
    {
        Assert.Equal(ServiceDisputeAiHold.None, Hold(ForSupplier()));
        Assert.Equal(ServiceDisputeAiHold.None, Hold(ForCustomer(3_000)));
    }

    [Fact]
    public void Hold_WithoutAProvider_IsUnavailable()
    {
        Assert.Equal(ServiceDisputeAiHold.Unavailable, Hold(ServiceDisputeAiAssessment.NotAvailable));
    }

    [Theory]
    [InlineData(null, null, 95)]
    [InlineData(ServiceDisputeStatus.ResolvedForCustomer, null, 95)]
    [InlineData(ServiceDisputeStatus.ResolvedForCustomer, 0, 95)]
    [InlineData(ServiceDisputeStatus.ResolvedForCustomer, 6_001, 95)]
    [InlineData(ServiceDisputeStatus.ResolvedForSupplier, 500, 95)]
    [InlineData(ServiceDisputeStatus.ResolvedForSupplier, null, 101)]
    [InlineData(ServiceDisputeStatus.ResolvedForSupplier, null, -1)]
    [InlineData(ServiceDisputeStatus.Withdrawn, null, 95)]
    public void Hold_AnAnswerOutsideTheRules_IsInvalid(ServiceDisputeStatus? outcome, int? refund, int confidence)
    {
        Assert.Equal(ServiceDisputeAiHold.Invalid, Hold(new ServiceDisputeAiAssessment(outcome, refund, confidence, [])));
    }

    [Fact]
    public void Hold_TheOrderOfTheChecks_TheSafestReasonWins()
    {
        var weak = ForCustomer(5_000, confidence: 40);

        Assert.Equal(ServiceDisputeAiHold.NoShow, Hold(weak, facts: Replied with { NoShow = true, SupplierReplied = false }));
        Assert.Equal(ServiceDisputeAiHold.NoSupplierReply, Hold(weak, facts: Replied with { SupplierReplied = false, Reason = ServiceDisputeReason.Other }));
        Assert.Equal(ServiceDisputeAiHold.ReasonOther, Hold(weak, facts: Replied with { Reason = ServiceDisputeReason.Other }));
        Assert.Equal(ServiceDisputeAiHold.BelowThreshold, Hold(weak));
        Assert.Equal(ServiceDisputeAiHold.RefundAboveMax, Hold(ForCustomer(5_000), policy: Auto with { AutoDecide = false }));
        Assert.Equal(ServiceDisputeAiHold.AutoOff, Hold(ForSupplier(), policy: Auto with { AutoDecide = false }));
    }

    [Fact]
    public void Hold_TheThresholdIsInclusive()
    {
        Assert.Equal(ServiceDisputeAiHold.None, Hold(ForSupplier(90)));
        Assert.Equal(ServiceDisputeAiHold.BelowThreshold, Hold(ForSupplier(89)));
    }

    [Fact]
    public void Hold_WithoutAMaximum_TheAiNeverRefundsAlone()
    {
        Assert.Equal(ServiceDisputeAiHold.RefundAboveMax, Hold(ForCustomer(1), policy: Auto with { MaxAutoRefundCents = null }));
        Assert.Equal(ServiceDisputeAiHold.None, Hold(ForSupplier(), policy: Auto with { MaxAutoRefundCents = null }));
    }

    [Fact]
    public void Hold_LessThanAnHourBeforeTheClose_LeavesNoTimeForAPerson()
    {
        Assert.Equal(ServiceDisputeAiHold.None, Hold(ForSupplier(), now: Opened.AddHours(23)));
        Assert.Equal(ServiceDisputeAiHold.NoTimeToReview, Hold(ForSupplier(), now: Opened.AddHours(23).AddMinutes(1)));
    }

    [Fact]
    public void AppliesAt_IsTheReviewTime_ButNeverAfterTheClose()
    {
        var review = TimeSpan.FromHours(4);

        Assert.Equal(Opened.AddHours(11), ServiceDisputeAiRules.AppliesAt(Opened.AddHours(7), Opened, review, Close));
        Assert.Equal(Opened.AddHours(24), ServiceDisputeAiRules.AppliesAt(Opened.AddHours(22), Opened, review, Close));
    }

    [Fact]
    public void CanRequestHumanReview_OnlyWhileAnAutomaticDecisionWaits_AndOnce()
    {
        var at = Opened.AddHours(11);

        Assert.True(ServiceDisputeAiRules.CanRequestHumanReview(ServiceDisputeStatus.AwaitingDecision, at, null));
        Assert.False(ServiceDisputeAiRules.CanRequestHumanReview(ServiceDisputeStatus.AwaitingDecision, null, null));
        Assert.False(ServiceDisputeAiRules.CanRequestHumanReview(ServiceDisputeStatus.AwaitingDecision, at, Opened));
        Assert.False(ServiceDisputeAiRules.CanRequestHumanReview(ServiceDisputeStatus.ResolvedForSupplier, at, null));
    }

    [Theory]
    [InlineData(90, null, true)]
    [InlineData(50, 1, true)]
    [InlineData(100, 3_000, true)]
    [InlineData(49, null, false)]
    [InlineData(101, null, false)]
    [InlineData(90, 0, false)]
    [InlineData(90, -5, false)]
    public void ValidPolicy_KeepsTheThresholdAndTheMaximumInTheirLimits(int threshold, int? max, bool valid)
    {
        Assert.Equal(valid, ServiceDisputeAiRules.ValidPolicy(threshold, max));
    }

    [Fact]
    public void CleanReasons_KeepsFiveShortSingleLineReasons()
    {
        var reasons = ServiceDisputeAiRules.CleanReasons(["a\nb", "  ", null, "x\u0007", new string('z', 400), "c", "d", "e", "f"]);

        Assert.Equal(5, reasons.Count);
        Assert.Equal("a b", reasons[0]);
        Assert.Equal(ServiceDisputeAiRules.MaxReasonLength, reasons[1].Length);
        Assert.DoesNotContain(reasons, r => r.Any(char.IsControl));
    }

    [Theory]
    [InlineData("redo", ServiceDisputeAsk.Redo)]
    [InlineData("partial_refund", ServiceDisputeAsk.PartialRefund)]
    [InlineData(" full_refund ", ServiceDisputeAsk.FullRefund)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TryParseAsk_ReadsTheWireNames(string? value, ServiceDisputeAsk? expected)
    {
        Assert.True(ServiceDisputeAiRules.TryParseAsk(value, out var ask));
        Assert.Equal(expected, ask);
        if (expected is { } named)
            Assert.Equal(value!.Trim(), ServiceDisputeAiRules.AskName(named));
    }

    [Theory]
    [InlineData("Redo")]
    [InlineData("refund")]
    public void TryParseAsk_AnUnknownNameIsRefused(string value)
    {
        Assert.False(ServiceDisputeAiRules.TryParseAsk(value, out _));
    }

    [Theory]
    [InlineData(null, ServiceDisputeSupplierOffer.None, true)]
    [InlineData("none", ServiceDisputeSupplierOffer.None, true)]
    [InlineData("redo", ServiceDisputeSupplierOffer.Redo, true)]
    [InlineData("refund", ServiceDisputeSupplierOffer.None, false)]
    public void TryParseOffer_ReadsTheWireNames(string? value, ServiceDisputeSupplierOffer expected, bool valid)
    {
        Assert.Equal(valid, ServiceDisputeAiRules.TryParseOffer(value, out var offer));
        Assert.Equal(expected, offer);
    }

    [Fact]
    public void HoldName_EveryHoldHasItsOwnWireName()
    {
        var names = Enum.GetValues<ServiceDisputeAiHold>().Select(ServiceDisputeAiRules.HoldName).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.All(names, n => Assert.Matches("^[a-z_]+$", n));
    }
}
