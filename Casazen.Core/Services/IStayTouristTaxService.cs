using Casazen.Core.Entities;
using Casazen.Core.TouristTax;

namespace Casazen.Core.Services;

/// <summary>
/// The tourist tax of a stay guest by guest (NF-46, ADR-037): what the check-in wizard shows and confirms, what the Octorate tax values and the
/// compliance status read. It sits next to <see cref="ITouristTaxService"/> (the rate table) and never replaces it; the booking price,
/// <c>Booking.TouristTax</c> and the check-out declaration (<c>StayCheckout.TouristTaxCollection</c>) are not touched. Callers scope the booking
/// or the property (the tenant filter and the host authorization) before calling; a row of another org is not found.
/// </summary>
public interface IStayTouristTaxService
{
    Task<StayTouristTaxView> GetAsync(Guid bookingId, CancellationToken cancellationToken = default);

    Task<StayTouristTaxView> SetExemptionsAsync(
        Guid bookingId,
        IReadOnlyList<GuestExemption> exemptions,
        string userId,
        CancellationToken cancellationToken = default);

    Task<StayTouristTaxView> SetCollectorAsync(
        Guid bookingId,
        TouristTaxCollector? collector,
        string userId,
        CancellationToken cancellationToken = default);

    Task<MunicipalityRateView> GetMunicipalityRateAsync(Guid propertyId, CancellationToken cancellationToken = default);

    Task<MunicipalityRateView> SaveMunicipalityRateAsync(
        Guid propertyId,
        MunicipalityRateInput input,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms the tax of the stay (ADR-037-R4): 422 <c>tax_not_calculable</c> while it is <see cref="TouristTaxQuoteStatus.RateUnavailable"/>,
    /// <see cref="TouristTaxQuoteStatus.ChildAgesRequired"/>, <see cref="TouristTaxQuoteStatus.CategoryRequired"/> or
    /// <see cref="TouristTaxQuoteStatus.NightlyPriceRequired"/>; otherwise replaces the <see cref="StayTouristTax"/> record and its lines
    /// (confirmation time and author, calculation hash, retention date of the check-out plus 10 years). Idempotent: a calculation already confirmed
    /// with the same hash changes nothing.
    /// </summary>
    Task<StayTouristTaxView> ConfirmAsync(Guid bookingId, string userId, CancellationToken cancellationToken = default);
}

public sealed record GuestExemption(int Position, string? Code);

public enum TouristTaxRateSource
{
    None = 0,

    Official = 1,

    HostDeclared = 2,

    Canton = 3,
}

/// <summary>The tax of a stay as the wizard shows it. No name, no document: positions only.</summary>
/// <param name="BookingId">The stay.</param>
/// <param name="Status">Outcome of the calculation.</param>
/// <param name="RateSource">Where the rates come from.</param>
/// <param name="MissingRate">True when no rate is known: the amounts are null, never 0.</param>
/// <param name="Nights">Nights of the stay.</param>
/// <param name="TaxableNights">Nights subject to the tax; 0 when not calculated.</param>
/// <param name="AgeRulesApply">True when the amounts depend on the age of the guests (each needs a date of birth).</param>
/// <param name="Categories">Accommodation categories of the comune, when the category is required.</param>
/// <param name="Total">Tax of the stay; null unless calculated.</param>
/// <param name="AmountDue">What the host must collect (0 when the channel collects); null unless calculated.</param>
/// <param name="Collector">Who collects the tax; null while unknown.</param>
/// <param name="CollectorSource">Where <paramref name="Collector"/> comes from.</param>
/// <param name="CollectorNeeded">A channel stay with no rule and no declaration: the host is asked who collected.</param>
/// <param name="Guests">One line per guest of the stay.</param>
/// <param name="Reasons">The exemption reasons the host may choose (active, not automatic), in order.</param>
/// <param name="ConfirmedAt">When the tax was confirmed; null when it never was.</param>
/// <param name="Stale">True when a confirmed record no longer matches the stay (rates, guests, exemptions or collector changed since).</param>
public sealed record StayTouristTaxView(
    Guid BookingId,
    TouristTaxQuoteStatus Status,
    TouristTaxRateSource RateSource,
    bool MissingRate,
    int Nights,
    int TaxableNights,
    bool AgeRulesApply,
    IReadOnlyList<string> Categories,
    decimal? Total,
    decimal? AmountDue,
    TouristTaxCollector? Collector,
    TouristTaxCollectorSource CollectorSource,
    bool CollectorNeeded,
    IReadOnlyList<StayTouristTaxGuestView> Guests,
    IReadOnlyList<TouristTaxExemptionReasonView> Reasons,
    DateTime? ConfirmedAt,
    bool Stale)
{
    public string Currency { get; init; } = StayCurrency.Default;

    /// <summary>The cantonal tax of a stay in Switzerland; <c>null</c> for any other stay.</summary>
    public SwissStayTouristTaxView? Switzerland { get; init; }
}

/// <param name="Canton">The canton of the property (<c>TI</c>); <c>null</c> while its Swiss municipality is not known.</param>
/// <param name="Gap">Why no amount is shown, when none is.</param>
public sealed record SwissStayTouristTaxView(string? Canton, SwissTouristTaxGap Gap);

/// <summary>The tax of one guest of the stay.</summary>
/// <param name="Position">The position of the guest in the stay.</param>
/// <param name="Nights">Nights of the stay.</param>
/// <param name="TaxableNights">Nights on which the guest is taxed; 0 when not calculated.</param>
/// <param name="Amount">Tax of the guest; null when the stay's tax is not calculated (never 0 for an unknown amount).</param>
/// <param name="ExemptionKind">Why the guest pays nothing, if so.</param>
/// <param name="ExemptionCode">The host's reason, or <see cref="TouristTaxExemptionReason.MinorAgeCode"/> for the age.</param>
public sealed record StayTouristTaxGuestView(
    int Position,
    int Nights,
    int TaxableNights,
    decimal? Amount,
    TouristTaxExemptionKind ExemptionKind,
    string? ExemptionCode);

public sealed record TouristTaxExemptionReasonView(string Code, string LabelKey);

public sealed record MunicipalityRateInput(
    decimal RatePerPersonPerNight,
    int? MaxNights,
    int MinimumAge,
    string? SeasonStart,
    string? SeasonEnd,
    DateOnly? EffectiveFrom,
    string? SourceNote);

/// <summary>The comune of a property for its tourist tax, and the rate the org declared for it.</summary>
/// <param name="PropertyId">The property.</param>
/// <param name="IstatCode">The ISTAT code of the comune, when the property has a trusted one.</param>
/// <param name="City">The name of the comune.</param>
/// <param name="OfficialRateInForce">True when an official rate is in force there today: no rate can be declared.</param>
/// <param name="Rate">The org's declared rate; null when none.</param>
public sealed record MunicipalityRateView(
    Guid PropertyId,
    string? IstatCode,
    string? City,
    bool OfficialRateInForce,
    OrgTouristTaxRate? Rate);
