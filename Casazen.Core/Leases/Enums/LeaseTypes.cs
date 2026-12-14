namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Type of a residential lease (LT-10, A7-13): it fixes the term rules and whether the rent is bound to a territorial
/// agreement. Separate from the tax regime (<see cref="LeaseTaxRegime"/>): a canone concordato lease can be under the
/// cedolare secca or the ordinary regime. Student leases (art. 5 c. 2 L. 431/1998) are not modelled.
/// </summary>
public enum LeaseContractType
{
    Libero = 0,

    Concordato = 1,

    /// <summary>
    /// Transitorio, L. 431/1998 art. 5 c. 1 and D.M. 16/01/2017 art. 2: from 1 to 18 months. Only the term is checked:
    /// the transitory needs documented in the contract are not modelled (see <c>canone_concordato.md</c>).
    /// </summary>
    Transitorio = 2,
}

public enum LeaseEventType
{
    Created,
    SigningInitiated,
    PartySignedDocument,
    AllPartiesSigned,
    RegistrationSubmitted,
    RegistrationConfirmed,
    RegistrationFailed,
    ErasureRequested,
    ImuNotificationExported,
    ImuNotificationMarkedSent,
    RegistrationAuthorized,
    RliExported,
    DeadlineReminderSent,

    StipulaDeclared,

    /// <summary>
    /// The landlord declared they sent the communication to the public-security authority for an extra-EU tenant
    /// (art. 7 D.Lgs. 286/1998, LT-07). Payload: the declared date. The only event that ticks the Questura item.
    /// </summary>
    QuesturaCommunicationMarkedDone,

    PropertyDeliveryDateDeclared,

    ReviewConfirmed,

    ReviewReopened,

    SentForSignature,

    SentRevoked,

    Imported,

    /// <summary>
    /// The landlord recorded a notice of non-renewal (LR-14): the lease will end with the current period instead of renewing by itself.
    /// Payload: <c>{landlord|tenant}:{yyyy-MM-dd}</c>, who gave it and the day it was given. No personal data.
    /// </summary>
    NoticeRecorded,

    NoticeRemoved,

    Terminated,

    TermRenewed,

    ConcordatoFacileAdminAccess,

    ConcordatoFacileGiftConsumed,

    ConcordatoFacileLinkGenerated,

    /// <summary>
    /// The landlord accepted the privacy notice for this lease before the guided contract form could be opened (CF-BE). Payload: JSON
    /// with <c>policyVersion</c>, the version of the notice that was current (<c>Legal:Documents:Privacy:Version</c>). No personal data.
    /// The signed link is made only for a lease that has this event for the current version. Appended last: the stored integers of
    /// the other types do not change.
    /// </summary>
    ConcordatoFacilePrivacyAccepted,

    /// <summary>
    /// The landlord recorded the withdrawal (recesso) the tenant sent (LR-OPS-1): the lease was ended early on the day the notice runs out
    /// (a <see cref="Terminated"/> event is written with it). Payload: <c>{reason}:{receivedOn}:{effectiveOn}:{noticeMonths}</c>, the
    /// reason name and the three facts, days as <c>yyyy-MM-dd</c>. No personal data. Appended last: the stored integers of the other types do not change.
    /// </summary>
    WithdrawalRecorded,

    /// <summary>
    /// The landlord marked a letter CasaZen had prepared as sent (LR-OPS-1). Payload: <c>{kind}:{means}:{sentOn}</c>, the names of
    /// <c>LeaseLetterKind</c> and <c>LeaseLetterMeans</c> and the day as <c>yyyy-MM-dd</c>. Nothing else: CasaZen does not send the letter and
    /// does not keep a copy of it. No personal data.
    /// </summary>
    LetterSent,

    /// <summary>
    /// The landlord recorded the renewal of the lease before the end of its period (LR-OPS-1): the end of the period moved forward and the
    /// rent plan was extended. Payload: <c>{Standard|Agreed}:{from}:{to}</c>, the first and last day of the period added (<c>yyyy-MM-dd</c>).
    /// Not the tacit renewal of the hourly job, which writes <see cref="TermRenewed"/>. No personal data.
    /// </summary>
    RenewalRecorded,

    /// <summary>
    /// The landlord recorded that he returned the security deposit (LR-OPS-1c). Payload: <c>{returnedOn}:{deposit}:{interestDue}:{deductions}:{returned}</c>,
    /// the day as <c>yyyy-MM-dd</c> and the four sums in euros with two decimals and a dot. No reason of a deduction and no personal data: CasaZen
    /// moves no money, it records what the landlord did outside it.
    /// </summary>
    DepositReturnRecorded,

    /// <summary>
    /// The tenant opened a maintenance request. Payload: <c>{requestId}:{urgency}</c>. No title and no personal data.
    /// Appended last: the stored integers of the other types do not change.
    /// </summary>
    MaintenanceRequested,

    MaintenanceDecided,

    MaintenancePaymentStarted,

    MaintenancePaid,

    CondominiumExpenseChosen,
}

public enum LeaseOrigin
{
    Created = 0,

    Imported = 1,
}

public enum LeaseStatus
{
    Draft,
    AwaitingSignature,
    PartiallySigned,
    Signed,
    RegistrationPending,
    SentToProvider,
    Registered,
    Rejected
}

public enum LeaseTaxRegime
{
    CedolareSecca = 0,

    Ordinario = 1,
}

/// <summary>
/// How a property is let (PM-01, decisions D16 and D19): the mode is <b>exclusive</b>, a property is either let for short
/// stays (the booking site, the calendar, the CIN and the compliance of D.L. 145/2023) or let long-term (leases), never
/// both at once. Stored as an integer in <c>Properties.RentalMode</c>: <b>append only</b>, never renumber or reuse a value
/// (a future <c>Both = 2</c> is left room for).
/// </summary>
/// <remarks>
/// Before PM-01 the only marker of a long-term property was implicit: no guests and no nightly rate
/// (<c>MaxGuests = 0</c> and <c>NightlyRate = 0</c>, audit A7-06). The rule that turns that marker into a mode when a
/// property is created without one is <see cref="Casazen.Core.Services.PropertyRentalModeRules.ResolveForCreation"/>;
/// the data migration <c>AddPropertyRentalMode</c> applies D19 to the existing rows. Runbook:
/// <c>docs/runbooks/property-rental-mode.md</c>.
/// </remarks>
public enum RentalMode
{
    /// <summary>Short stays: the default, the mode of every property that existed before PM-01 unless D19 says otherwise.</summary>
    Short = 0,

    /// <summary>Long-term leases: not published, not bookable and outside the short-rent compliance and CIN alerts.</summary>
    Long = 1,
}
