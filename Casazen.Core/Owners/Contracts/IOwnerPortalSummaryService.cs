using Casazen.Core.Services;

namespace Casazen.Core.Owners.Contracts;

// The net is the owner's net of the stays (after the portal and agency commissions and the costs) before the withholding and the advances; the transfer
// is the «saldo» and is shown apart (PaidAmount).
public sealed record OwnerPortalLastStatement(
    Guid StatementId,
    Guid AgencyId,
    string AgencyName,
    int Year,
    int Month,
    decimal Net,
    bool Paid,
    DateOnly? PaidOn,
    decimal? PaidAmount);

public sealed record OwnerPortalNextPayout(int Year, int Month, decimal Net);

public sealed record OwnerPortalCurrencySummary(
    string Currency,
    decimal YearNet,
    decimal YearNetEstimate,
    OwnerPortalLastStatement? LastStatement,
    OwnerPortalNextPayout? NextPayoutEstimate);

public sealed record OwnerPortalNights(
    int MonthBooked,
    int MonthOwnStays,
    int MonthAvailable,
    decimal MonthOccupancy,
    int YearBooked,
    int YearOwnStays);

public sealed record OwnerPortalPropertySummary(
    Guid PropertyId,
    Guid AgencyId,
    string Name,
    string? ShortCode,
    string? City,
    string Currency,
    int MonthBooked,
    int MonthOwnStays,
    decimal MonthOccupancy,
    decimal MonthNet,
    bool IsFinal);

public sealed record OwnerPortalSummary(
    int Year,
    int Month,
    IReadOnlyList<OwnerPortalCurrencySummary> Currencies,
    OwnerPortalNights Nights,
    IReadOnlyList<OwnerPortalPropertySummary> Properties);

public interface IOwnerPortalSummaryService
{
    Task<OwnerPortalSummary> GetAsync(OwnerPortalAccess access, int? year, int? month, CancellationToken ct = default);
}

public static class OwnerPortalSummaryErrors
{
    public const string MonthInvalid = "owner_portal_month_invalid";
    public const string MonthInvalidMessageKey = "OwnerPortalMonthInvalid";
}
