using Casazen.Core.Options;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Configuration;

/// <summary>
/// SP-15c-c (decision VT-D16): the times of the complaint and the dispute are configuration, validated at startup, never constants — the product owner
/// changes them without a release. The defaults follow the decision of 2026-12-09 (a dispute closes within the day): 6 hours for the supplier to reply, 12 for
/// the admins to decide, 24 after the opening for the system to decide for the customer, at least 24 after the end of the work for CasaZen to open the no-show complaint.
/// </summary>
public class SupplierPaymentsDisputeOptionsTests
{
    private static SupplierPaymentsOptions Valid() => new() { CommissionPercent = 10m };

    [Fact]
    public void TheDefaults_AreTheOnesOfTheDecision_AndAreValid()
    {
        var options = Valid();

        Assert.Empty(options.Validate());
        Assert.Equal(6, options.DisputeSupplierReplyHours);
        Assert.Equal(12, options.DisputeDecisionTargetHours);
        Assert.Equal(24, options.DisputeCloseHours);
        Assert.Equal(24, options.DisputeNoShowHours);
        Assert.Equal(30, options.DisputeRefundAlertMinutes);
        Assert.Equal(TimeSpan.FromHours(6), options.DisputeSupplierReply);
        Assert.Equal(TimeSpan.FromHours(12), options.DisputeDecisionTarget);
        Assert.Equal(TimeSpan.FromHours(24), options.DisputeClose);
        Assert.Equal(TimeSpan.FromHours(24), options.DisputeNoShow);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(48)]
    [InlineData(720)]
    public void TheTimes_InsideTheRange_AreValid(int hours)
    {
        var options = Valid();
        options.DisputeSupplierReplyHours = hours;
        options.DisputeDecisionTargetHours = hours;
        options.DisputeNoShowHours = hours;
        options.DisputeCloseHours = hours;
        Assert.Equal(TimeSpan.FromHours(Math.Max(24, hours)), options.DisputeNoShow);

        Assert.Empty(options.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(721)]
    public void TheTimes_OutsideTheRange_AreRefusedAtStartup_EachByName(int hours)
    {
        var reply = Valid();
        reply.DisputeSupplierReplyHours = hours;
        Assert.Contains("SupplierPayments__DisputeSupplierReplyHours", Assert.Single(reply.Validate()), StringComparison.Ordinal);

        var decision = Valid();
        decision.DisputeDecisionTargetHours = hours;
        Assert.Contains("SupplierPayments__DisputeDecisionTargetHours", Assert.Single(decision.Validate()), StringComparison.Ordinal);

        var noShow = Valid();
        noShow.DisputeNoShowHours = hours;
        Assert.Contains("SupplierPayments__DisputeNoShowHours", Assert.Single(noShow.Validate()), StringComparison.Ordinal);

        var close = Valid();
        close.DisputeCloseHours = hours;
        Assert.Contains("SupplierPayments__DisputeCloseHours", Assert.Single(close.Validate()), StringComparison.Ordinal);

        Assert.False(new SupplierPaymentsOptionsValidator().Validate(null, reply).Succeeded);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(1_440, true)]
    [InlineData(0, false)]
    [InlineData(1_441, false)]
    public void TheRefundAlert_IsBetweenOneMinuteAndADay(int minutes, bool valid)
    {
        var options = Valid();
        options.DisputeRefundAlertMinutes = minutes;

        Assert.Equal(valid, options.Validate().Count == 0);
    }

    [Fact]
    public void TheValuesAreReadFromTheConfiguration_UnderTheSectionOfThePayments()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SupplierPayments:CommissionPercent"] = "10",
                ["SupplierPayments:DisputeSupplierReplyHours"] = "24",
                ["SupplierPayments:DisputeDecisionTargetHours"] = "96",
                ["SupplierPayments:DisputeNoShowHours"] = "12",
                ["SupplierPayments:DisputeCloseHours"] = "36",
                ["SupplierPayments:DisputeRefundAlertMinutes"] = "15",
            })
            .Build();

        var options = configuration.GetSection(SupplierPaymentsOptions.SectionName).Get<SupplierPaymentsOptions>()!;

        Assert.Empty(options.Validate());
        Assert.Equal(24, options.DisputeSupplierReplyHours);
        Assert.Equal(96, options.DisputeDecisionTargetHours);
        Assert.Equal(12, options.DisputeNoShowHours);
        Assert.Equal(TimeSpan.FromHours(24), options.DisputeNoShow);
        Assert.Equal(36, options.DisputeCloseHours);
        Assert.Equal(15, options.DisputeRefundAlertMinutes);
    }
}
