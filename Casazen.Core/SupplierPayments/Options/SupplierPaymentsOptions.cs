using Casazen.Core.Suppliers;
using Microsoft.Extensions.Options;

namespace Casazen.Core.Options;

/// <summary>
/// Section <c>SupplierPayments</c> (SP-15a): the commission CasaZen keeps on the services paid inside CasaZen, and the times of
/// the payment requests. Env vars <c>SupplierPayments__*</c>. Context <c>docs/documentazione-tecnica.md#12-marketplace-fornitori-e-interventi</c> and
/// <c>docs/documentazione-tecnica.md#9-pagamenti-fiscalità-e-abbonamenti</c>.
/// </summary>
/// <remarks>
/// <para><b>The commission is configuration, never code (decision D3).</b> There is no default of the percentage in this class:
/// the committed <c>appsettings.json</c> carries the 10 the product owner confirmed on 2026-12-18 and
/// <see cref="CommissionPercent"/> is validated at startup (<see cref="SupplierPaymentsOptionsValidator"/>): a deployment
/// without it, or with a value outside 0 to <see cref="MaxCommissionPercent"/>, does not start. Nothing computes with a literal
/// percentage: a payment keeps the percentage it was created with (<c>ServiceRequestPayment.CommissionPercent</c>). Since
/// 2026-12-04 it is CasaZen's guarantee, added on top of the supplier's price; a supplier's own percentage
/// (<c>SupplierProfile.CommissionPercentOverride</c>) no longer changes what a payment carries.</para>
/// <para>The VAT on the commission and DAC7 are open (<b>[CONSULENTE FISCALE]</b>, decision D4): no rate lives here.</para>
/// </remarks>
public sealed class SupplierPaymentsOptions
{
    public const string SectionName = "SupplierPayments";

    public const decimal MaxCommissionPercent = 50m;

    public const int MinDays = 1;

    public const int MaxDays = 365;

    public decimal? CommissionPercent { get; set; }

    public int LateAfterDays { get; set; } = 7;

    public int[] ReminderDays { get; set; } = [];

    public int PaymentLinkValidityDays { get; set; } = 30;

    public int MinAmountCents { get; set; } = 50;

    /// <summary>
    /// The VAT rate of CasaZen's commission, as a percentage (0 to 100). <b>[CONSULENTE FISCALE]</b> (decision D4): <b>empty</b>
    /// until the tax consultant decides whether the commission percentage already includes VAT or VAT is added on top. Nothing
    /// computes with it and no payment stores a VAT amount (<c>FeeVatMode</c> and <c>FeeVatCents</c> stay empty): the monthly
    /// commission export (SP-15b) only shows it in its <c>vat_percent</c> column, for the manual invoice. No default in code. Env
    /// var <c>SupplierPayments__CommissionVatPercent</c>.
    /// </summary>
    public decimal? CommissionVatPercent { get; set; }

    public const decimal MaxVatPercent = 100m;

    /// <summary>
    /// Longest a card block may last, in hours, that the configuration allows: Stripe keeps a block for 7 days for most cards but for
    /// 4 days 18 hours (114 hours) for a Visa charged without the cardholder present (VT-D22), so CasaZen never relies on more than
    /// four days.
    /// </summary>
    public const int MaxAuthorizationValidityHours = 96;

    public const int MaxReleaseAfterMinutes = 7 * 24 * 60;

    /// <summary>
    /// How long CasaZen treats the block of a customer's card as usable, in hours (48). It is the longest a supplier has to accept a
    /// booking: after it the capture is refused, the block is released and the request is closed. <b>Far below</b> what a card keeps
    /// (<see cref="MaxAuthorizationValidityHours"/>), so a booking is never left "paid" with no money behind it. Env var
    /// <c>SupplierPayments__AuthorizationValidityHours</c>, 1 to <see cref="MaxAuthorizationValidityHours"/>.
    /// </summary>
    public int AuthorizationValidityHours { get; set; } = 48;

    public int ReleaseAfterMinutes { get; set; } = 60;

    /// <summary>
    /// The longest CasaZen means to hold a payer's money before releasing it, in days (2). <b>A decision of the product owner</b>
    /// (2026-12-09): the money is held on the day of the job and released, to the supplier or back to the payer, by the next day; the
    /// customer has one day to complain and a dispute is closed within the day (<see cref="DisputeCloseHours"/>). Two days leave room for
    /// a dispute opened at the end of the window. This is a setting, never a constant. It does not move any money:
    /// it makes the admins warned <see cref="HoldWarningDays"/> days before a held payment reaches it. Env var
    /// <c>SupplierPayments__MaxHoldDays</c>, 1 to 365.
    /// </summary>
    public int MaxHoldDays { get; set; } = 2;

    public int HoldWarningDays { get; set; } = 1;

    /// <summary>
    /// Minutes before the first new try of a transfer Stripe refused, or that could not be made because the supplier's account is not
    /// ready (15). Stripe does not retry a failed transfer by itself (VT-D22), so the release job does, doubling the wait each time up to
    /// <see cref="TransferRetryMaxMinutes"/>. Env var <c>SupplierPayments__TransferRetryBaseMinutes</c>, 1 to 1440.
    /// </summary>
    public int TransferRetryBaseMinutes { get; set; } = 15;

    public int TransferRetryMaxMinutes { get; set; } = 720;

    public int TransferAlertAfterAttempts { get; set; } = 5;

    /// <summary>
    /// The payment a host makes from the link for a completed job goes through CasaZen (<c>true</c>, the default: SP-15c-b, decision VT-D1): the
    /// card is charged on the <b>platform</b>, CasaZen holds the money and releases the supplier's part the <see cref="ReleaseAfterMinutes"/> after
    /// the charge (or when the host says "all fine"). <c>false</c> keeps the model of SP-15a (a direct charge on the supplier's own account, CasaZen
    /// holds nothing) for the payments <b>created from then on</b>; payments already created follow the model they were created with. It is the way
    /// back if the held model has to be switched off in an environment without a deploy; it does not touch the booking of a showcase customer, whose
    /// card is always blocked for CasaZen. Env var <c>SupplierPayments__HeldForHosts</c>.
    /// </summary>
    public bool HeldForHosts { get; set; } = true;

    /// <summary>
    /// How long after the service the money of a guaranteed payment stays with CasaZen, in hours (24): the
    /// client can open a dispute in that time, and the supplier is paid when it ends or as soon as the client says "all fine". Env var
    /// <c>SupplierPayments__GuaranteeWindowHours</c>, 1 to <see cref="MaxDisputeHours"/>.
    /// </summary>
    public int GuaranteeWindowHours { get; set; } = 24;

    public const int MaxDisputeHours = 30 * 24;

    // A dispute is closed within the day it is opened (decision of the product owner, 2026-12-09): the supplier replies within hours,
    // the admins aim to decide within half a day, and what is still undecided after DisputeCloseHours is decided for the customer.
    public int DisputeSupplierReplyHours { get; set; } = 6;

    public int DisputeDecisionTargetHours { get; set; } = 12;

    public int DisputeCloseHours { get; set; } = 24;

    private const int MinimumNoShowHours = 24;

    public int DisputeNoShowHours { get; set; } = MinimumNoShowHours;

    public int DisputeRefundAlertMinutes { get; set; } = 30;

    // How long both parties have to ask for a person before an automatic decision of the AI applies (Features:ServiceDisputeAiTriage). Never past
    // the end of the dispute's day: the decision then applies at DisputeCloseHours, before the default for the customer would.
    public int DisputeAiReviewHours { get; set; } = 4;

    public TimeSpan DisputeAiReview => TimeSpan.FromHours(DisputeAiReviewHours);

    public TimeSpan DisputeSupplierReply => TimeSpan.FromHours(DisputeSupplierReplyHours);

    public TimeSpan DisputeDecisionTarget => TimeSpan.FromHours(DisputeDecisionTargetHours);

    // Existing deployments may still specify 12 hours. Always allow a full day after the scheduled end.
    public TimeSpan DisputeNoShow => TimeSpan.FromHours(Math.Max(MinimumNoShowHours, DisputeNoShowHours));

    public TimeSpan DisputeClose => TimeSpan.FromHours(DisputeCloseHours);

    public TimeSpan AuthorizationValidity => TimeSpan.FromHours(AuthorizationValidityHours);

    public TimeSpan ReleaseAfter => TimeSpan.FromMinutes(ReleaseAfterMinutes);

    public TimeSpan GuaranteeWindow => TimeSpan.FromHours(GuaranteeWindowHours);

    public IReadOnlyList<int> EffectiveReminderDays =>
        ReminderDays is { Length: > 0 } ? ReminderDays.Distinct().Order().ToArray() : [2, 7];

    public decimal RequireCommissionPercent() =>
        CommissionPercent
        ?? throw new InvalidOperationException("SupplierPayments__CommissionPercent is not configured (validated at startup).");

    public IReadOnlyList<string> Validate()
    {
        var failures = new List<string>();
        if (CommissionPercent is not { } percent)
        {
            failures.Add(
                $"{SectionName}__CommissionPercent is missing: set the commission CasaZen keeps on the services paid inside CasaZen "
                + $"(0 to {MaxCommissionPercent}). It is never taken from the code.");
        }
        else if (percent is < 0m or > MaxCommissionPercent || decimal.Round(percent, 2) != percent)
        {
            failures.Add($"{SectionName}__CommissionPercent must be between 0 and {MaxCommissionPercent} with at most two decimals.");
        }

        if (LateAfterDays is < MinDays or > MaxDays)
            failures.Add($"{SectionName}__LateAfterDays must be between {MinDays} and {MaxDays} days.");
        if (PaymentLinkValidityDays is < MinDays or > MaxDays)
            failures.Add($"{SectionName}__PaymentLinkValidityDays must be between {MinDays} and {MaxDays} days.");
        if (ReminderDays.Any(day => day is < MinDays or > MaxDays))
            failures.Add($"{SectionName}__ReminderDays must be days between {MinDays} and {MaxDays}.");
        if (MinAmountCents is < 1 or > ServiceRequestLimits.MaxAmountCents)
            failures.Add($"{SectionName}__MinAmountCents must be between 1 and {ServiceRequestLimits.MaxAmountCents} cents.");
        if (CommissionVatPercent is { } vat && (vat is < 0m or > MaxVatPercent || decimal.Round(vat, 2) != vat))
            failures.Add($"{SectionName}__CommissionVatPercent must be empty or between 0 and {MaxVatPercent} with at most two decimals.");

        if (AuthorizationValidityHours is < 1 or > MaxAuthorizationValidityHours)
        {
            failures.Add(
                $"{SectionName}__AuthorizationValidityHours must be between 1 and {MaxAuthorizationValidityHours} hours "
                + "(a card block lasts 4 days 18 hours at the least: VT-D22).");
        }

        if (ReleaseAfterMinutes is < 0 or > MaxReleaseAfterMinutes)
            failures.Add($"{SectionName}__ReleaseAfterMinutes must be between 0 and {MaxReleaseAfterMinutes} minutes.");
        if (MaxHoldDays is < MinDays or > MaxDays)
            failures.Add($"{SectionName}__MaxHoldDays must be between {MinDays} and {MaxDays} days.");
        if (HoldWarningDays < 0 || HoldWarningDays > MaxHoldDays)
            failures.Add($"{SectionName}__HoldWarningDays must be between 0 and {SectionName}__MaxHoldDays.");
        if (TransferRetryBaseMinutes is < 1 or > 1440)
            failures.Add($"{SectionName}__TransferRetryBaseMinutes must be between 1 and 1440 minutes.");
        if (TransferRetryMaxMinutes < TransferRetryBaseMinutes || TransferRetryMaxMinutes > MaxReleaseAfterMinutes)
            failures.Add($"{SectionName}__TransferRetryMaxMinutes must be between {SectionName}__TransferRetryBaseMinutes and {MaxReleaseAfterMinutes} minutes.");
        if (TransferAlertAfterAttempts is < 1 or > 100)
            failures.Add($"{SectionName}__TransferAlertAfterAttempts must be between 1 and 100.");

        if (DisputeSupplierReplyHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__DisputeSupplierReplyHours must be between 1 and {MaxDisputeHours} hours.");
        if (DisputeDecisionTargetHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__DisputeDecisionTargetHours must be between 1 and {MaxDisputeHours} hours.");
        if (DisputeNoShowHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__DisputeNoShowHours must be between 1 and {MaxDisputeHours} hours.");
        if (DisputeAiReviewHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__DisputeAiReviewHours must be between 1 and {MaxDisputeHours} hours.");
        if (DisputeCloseHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__DisputeCloseHours must be between 1 and {MaxDisputeHours} hours.");
        if (GuaranteeWindowHours is < 1 or > MaxDisputeHours)
            failures.Add($"{SectionName}__GuaranteeWindowHours must be between 1 and {MaxDisputeHours} hours.");
        if (DisputeRefundAlertMinutes is < 1 or > 1440)
            failures.Add($"{SectionName}__DisputeRefundAlertMinutes must be between 1 and 1440 minutes.");
        return failures;
    }
}

public sealed class SupplierPaymentsOptionsValidator : IValidateOptions<SupplierPaymentsOptions>
{
    public ValidateOptionsResult Validate(string? name, SupplierPaymentsOptions options)
    {
        var failures = options.Validate();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
