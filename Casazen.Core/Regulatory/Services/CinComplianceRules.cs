using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Services;

/// <summary>
/// CIN status as the API exposes it. The deadline is configuration (<c>Cin:ExposureDeadline</c>), not a constant: see
/// <see cref="CinDeadlineCalendar"/> (CO-20).
/// </summary>
/// <remarks>
/// CIN compliance and alerts apply <b>only to short-rent (STR) properties</b> (CO-20, PO decision 2026-10-08).
/// Long-rent (LTR) properties — owned by users with <c>RentalType.LongTerm</c> — are excluded from CIN
/// checks and alerts. The filter is applied upstream in <c>CinDeadlineAlertService</c>.
/// </remarks>
public static class CinComplianceRules
{
    /// <summary>Computed CIN status as the lowercase API value: "valid", "missing" or "invalid" (see <see cref="CinFormat"/>).</summary>
    public static string ResolveStatus(string? cinCode) => CinFormat.GetStatus(cinCode) switch
    {
        CinStatus.Valid => "valid",
        CinStatus.Missing => "missing",
        _ => "invalid",
    };

    public static bool IsCompliant(string? cinCode) => CinFormat.IsValid(cinCode);

    // The CIN is an Italian obligation (D.L. 145/2023): a Swiss property has none, so it is never alerted, listed or counted as without a CIN.
    // The query form of CinFormat.IsRequiredForCountry; the stored country is upper case, trimmed here as the other country predicates do.
    public static Expression<Func<Property, bool>> IsRequiredFor { get; } =
        p => p.Country == null || p.Country.Trim().ToUpper() != "CH";

    // Guests are shown a CIN only where it is an obligation: a Swiss property has none to show. The stored value is never changed (a CIN left on
    // a property that moved to Switzerland is kept for the host); whether an Italian CIN is valid enough to show stays the caller's rule.
    public static string? GuestFacing(string? country, string? cinCode) =>
        CinFormat.IsRequiredForCountry(country?.Trim()) ? cinCode : null;
}
