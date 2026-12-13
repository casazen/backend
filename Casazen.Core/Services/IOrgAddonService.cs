namespace Casazen.Core.Services;

public static class OrgAddonStates
{
    public const string Active = "active";
    public const string Available = "available";
    public const string Unavailable = "unavailable";
}

public static class OrgAddonReasons
{
    public const string NoSubscription = "no_subscription";
    public const string PlanTooLow = "plan_too_low";
    public const string NotSelfService = "not_self_service";
    public const string NotOffered = "not_offered";
    public const string RequiresOther = "requires_other";
}

/// <param name="IncludedInPlan">The plan the org pays for already carries the add-on: turning it on adds nothing to the subscription.</param>
/// <param name="Reason">Why an <see cref="OrgAddonStates.Unavailable"/> add-on cannot be added from the app (one of <see cref="OrgAddonReasons"/>).</param>
public sealed record OrgAddonOffer(
    string Code,
    string Context,
    string State,
    string? Reason,
    bool IncludedInPlan,
    decimal? PriceMonthly,
    decimal? PricePerPropertyMonthly,
    IReadOnlyList<string> Requires,
    int? IncludedMonthlySends = null);

public interface IOrgAddonService
{
    /// <summary>
    /// The add-ons of the offer the org may use, with what each costs on top of its subscription and whether it can be added now. Empty for an org
    /// that never went through the commercial signup: it has no add-ons to buy.
    /// </summary>
    Task<IReadOnlyList<OrgAddonOffer>> ListAsync(Guid orgId, CancellationToken ct = default);

    /// <summary>
    /// Adds <paramref name="code"/> to the org's subscription: the monthly price joins the subscription (prorated for the rest of the current period, and
    /// charged with the next invoice), or, for an add-on the plan already carries, only turns it on. Returns the add-ons the org uses afterwards.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.NotFoundException"><c>addon_unknown</c>.</exception>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException"><c>addon_already_active</c>, <c>addon_no_subscription</c>.</exception>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException"><c>addon_plan_too_low</c>, <c>addon_not_self_service</c>, <c>addon_not_offered</c>, <c>addon_requires_other</c>.</exception>
    Task<IReadOnlyList<string>> PurchaseAsync(Guid orgId, string code, CancellationToken ct = default);

    /// <summary>Compensates interrupted purchases under the same org billing lock.</summary>
    Task RecoverPendingPurchasesAsync(CancellationToken ct = default) => Task.CompletedTask;
}
