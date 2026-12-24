using Casazen.Core.Authorization;
using Casazen.Core.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// The obligations of each property the caller reaches, one row per property: the police, the statistics, the tourist tax and the CIN. It decides nothing by itself:
/// every state comes from <see cref="IComplianceStatusService"/> and from the days still to notify in Switzerland, so a row never disagrees with the cockpit.
/// </summary>
public interface IPropertyObligationsService
{
    Task<IReadOnlyList<PropertyObligations>> GetAsync(HostScope scope, CancellationToken ct);
}

public enum ObligationArea
{
    Italy = 1,
    Ticino = 2,
    Switzerland = 3,
}

public enum ObligationState
{
    NotRequired = 1,

    /// <summary>Nothing is due now. It is not a proof: only <see cref="Compliant"/> is.</summary>
    NothingDue = 2,

    Compliant = 3,

    InProgress = 4,

    ToDo = 5,

    Problem = 6,

    /// <summary>This environment does not talk to the authority, so nothing is told about it.</summary>
    NotActive = 7,
}

/// <param name="Count">How many stays, days or months wait for the host.</param>
/// <param name="Reason">A <see cref="ComplianceReasonCodes"/> code; null when there is nothing to explain.</param>
/// <param name="Period">The oldest month that waits (<c>yyyy-MM</c>).</param>
public sealed record ObligationStatus(ObligationState State, int Count = 0, string? Reason = null, string? Period = null, DateTime? DueAt = null);

public sealed record PropertyObligations(
    Guid PropertyId,
    string PropertyName,
    string? ShortCode,
    string City,
    ObligationArea Area,
    ObligationStatus Police,
    ObligationStatus Istat,
    ObligationStatus TouristTax,
    string? CinCode,
    CinStatus? CinStatus);
