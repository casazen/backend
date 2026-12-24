using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Utilities;

namespace Casazen.Core.Services;

/// <summary>
/// The compliance traffic light of the items of the cockpit (E03/F02/US01/T03, NF-52, NF-50, CHK-12): for the properties and stays a
/// caller reaches, whether the host is compliant, in progress or has to act, and why. It reads facts and never decides by itself: every
/// light comes from <see cref="ComplianceLightRules"/>, the one rule class, and <b>green exists only with an archived proof</b>.
/// </summary>
/// <remarks>
/// <para><b>What goes in.</b> Alloggiati Web, per stay (the receipt of the arrival day, a send entrusted to the channel manager, a stay
/// declared sent, a connection that is not active); the identity of the guest who leaves the document; the connection and the credentials
/// of the property; ISTAT and tourist tax, per property and month; the municipality tax rate; the CIN. <b>What does not</b>: an Octorate
/// handoff (starting it, or the host coming back from it) is never evidence. Where the outcome is held only by Octorate and CasaZen has no
/// proof, the light is yellow with <see cref="ComplianceReasonCodes.ExternalVerificationRequired"/> and the handoff topic; a deadline
/// CasaZen owns can still make it red, and a proof CasaZen holds can still make it green.</para>
/// <para><b>Scope.</b> Every read is of the properties and stays <paramref name="scope"/> reaches (<c>InScope</c>): a collaborator «Solo
/// alcuni» gets the lights of its own properties and nothing of the others. The service never checks roles.</para>
/// </remarks>
public interface IComplianceStatusService
{
    Task<ComplianceStatusResult> EvaluateAsync(HostScope scope, CancellationToken ct);

    /// <summary>
    /// The same decisions for the stays that arrived in <paramref name="window"/> and the closed months wholly inside it, whatever their age
    /// (the coverage report of the proof archive, E03/F02/US03/T01): a report on last year's months does not stop at the lookback of the
    /// cockpit, and the stays of a property deleted since are still there (compliance exports). It judges the state of those obligations
    /// <b>now</b> and holds only the Alloggiati, ISTAT and tourist tax items: the identity, the connection, the credentials, the CIN and the
    /// tax rate, which are about the present of a property, are not part of it. Nothing is read from Octorate, so a stay entrusted to the
    /// channel manager stays «external verification required» and the report does not depend on its availability.
    /// </summary>
    Task<ComplianceStatusResult> EvaluateAsync(HostScope scope, ComplianceStatusWindow window, CancellationToken ct);

    /// <summary>
    /// The Alloggiati status of ONE stay, by the same facts and the same rules as the cockpit (E20/F01/US01/T02): the sender, where its guests stand on
    /// the channel manager (entrusted, failed, in progress), the state of each guest (position, state, error code, attempts, last attempt), the archived
    /// receipt that covers the arrival day, the light the cockpit would show and the actions that can help. <c>null</c> when the stay is not one the
    /// caller reaches (another org's, one outside the reach of a collaborator «Solo alcuni», or one that does not exist): the same answer for all three.
    /// </summary>
    Task<ComplianceStayStatus?> GetStayStatusAsync(HostScope scope, Guid bookingId, CancellationToken ct);

    /// <summary>
    /// Which of the stays <paramref name="bookingIds"/> of the org <paramref name="orgId"/> an archived receipt of their arrival day turns green (E20/F02/US01/T01 and T02, NF-43,
    /// NF-121): the verdict of <see cref="ComplianceLightRules.Alloggiati"/> for each of those that owe the communication (the one definition) and whose arrival day has come,
    /// taken with a receipt of that day as the proof, by the same facts and the same rules as the cockpit. It is the one definition of a stay «covered by a receipt» for what the
    /// host sees and for what is deleted: the summary and the answer of an upload count the stays it returns, and the deletion of the guests' documents deletes for them alone. A
    /// stay whose communication failed (an error, a rejection, a guest the channel manager could not take) or was only partly accepted is red whatever receipt exists, so it is
    /// never among them. A system read of one org (a job has no caller): the caller passes the ids it is entitled to and nothing outside <paramref name="orgId"/> is read.
    /// Nothing is read from Octorate.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetStaysAReceiptTurnsGreenAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct);
}

/// <summary>
/// The Alloggiati status of one stay as the per-stay API and the booking page show it (E20/F01/US01/T02, NF-43, NF-52): the one truth the cockpit shares.
/// No personal data: positions, states and codes.
/// </summary>
/// <param name="BookingId">The stay.</param>
/// <param name="PropertyId">Its property.</param>
/// <param name="Sender">Who sends the communication, as far as CasaZen can rely on it (the channel manager only while the connector is on).</param>
/// <param name="Status">The status the stay reads: «entrusted» or «write failed» for a channel-manager stay (<see cref="AlloggiatiStatusRules.WithChannelManager"/>), otherwise as before; <see cref="AlloggiatiWebStatus.NotDue"/> for a stay that owes nothing (a no-show, a request still waiting, a cancelled booking) unless its communication was sent.</param>
/// <param name="ChannelManager">Where the guests stand on the channel manager; <see cref="ChannelManagerWriteState.NotApplicable"/> when it is not the sender.</param>
/// <param name="Guests">The guests written (or being written) to the channel manager, by position; empty when it is not the sender.</param>
/// <param name="ReceiptProof">The archived receipt of the arrival day (a receipt CasaZen holds, or one the host uploaded); <c>null</c> when none: green needs it.</param>
/// <param name="Verdict">The light and the action of the cockpit for the stay; <c>null</c> before its arrival day, when nothing is due.</param>
/// <param name="Actions">What can help (<see cref="AlloggiatiStayActions"/>); empty when nothing, and always for a stay that owes nothing.</param>
public sealed record ComplianceStayStatus(
    Guid BookingId,
    Guid PropertyId,
    ComplianceSenderType Sender,
    AlloggiatiWebStatus Status,
    ChannelManagerWriteState ChannelManager,
    IReadOnlyList<ChannelManagerGuestFact> Guests,
    ComplianceProof? ReceiptProof,
    ComplianceStayVerdict? Verdict,
    IReadOnlyList<string> Actions);

public sealed record ComplianceStatusWindow(DateOnly From, DateOnly To, Guid? PropertyId = null);

public enum ComplianceItemKind
{
    Alloggiati = 1,

    Identity = 2,

    Connection = 3,

    Credentials = 4,

    Istat = 5,

    TouristTax = 6,

    MunicipalityRate = 7,

    Cin = 8,

    /// <summary>
    /// The notification of the guests of a stay at a Swiss property to the cantonal authority (the Ticino police, or the authority of another canton the assisted
    /// notification covers): a row of the coverage report only, never an item of the traffic light. Serialized by name: rename it only with the clients.
    /// </summary>
    SwissGuestNotification = 9,
}

public enum ComplianceEvidenceClass
{
    /// <summary>An archived proof CasaZen holds (a receipt, a declaration, a valid CIN, a passed verification): the only thing that makes an item green.</summary>
    OfficialProof = 1,

    ExternalVerificationRequired = 2,

    Missing = 3,

    NotApplicable = 4,
}

public sealed record ComplianceProof
{
    public ComplianceProof(string reference, string source, DateTime? verifiedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        Reference = reference;
        Source = source;
        VerifiedAt = verifiedAt;
    }

    public string Reference { get; }

    public string Source { get; }

    public DateTime? VerifiedAt { get; }
}

public static class ComplianceEvidenceSources
{
    public const string CasazenReceipt = "casazen_receipt";

    public const string ManualUpload = "manual_upload";

    /// <summary>The CIN, checked against the official format (<c>CinFormat</c>, computed on read and never stored).</summary>
    public const string CinFormatCheck = "cin_format";

    public const string BiometricLog = "biometric_log";

    public const string OperatorDecision = "operator_decision";

    public const string Octorate = "octorate";

    public const string IstatRegion = "istat_region";
}

public sealed record ComplianceVerdict
{
    private ComplianceVerdict(
        ComplianceLight light,
        string reason,
        ComplianceEvidenceClass evidenceClass,
        string? evidenceSource,
        string? proofReference,
        DateTime? lastVerifiedAt,
        OctorateHandoffTopic? handoffTopic)
    {
        Light = light;
        NeedsAttention = light != ComplianceLight.Green;
        Reason = reason;
        EvidenceClass = evidenceClass;
        EvidenceSource = evidenceSource;
        ProofReference = proofReference;
        LastVerifiedAt = lastVerifiedAt;
        HandoffTopic = handoffTopic;
    }

    public ComplianceLight Light { get; }

    public string Reason { get; }

    public ComplianceEvidenceClass EvidenceClass { get; }

    public string? EvidenceSource { get; }

    public string? ProofReference { get; }

    public DateTime? LastVerifiedAt { get; }

    public OctorateHandoffTopic? HandoffTopic { get; }

    public bool NeedsAttention { get; private init; }

    internal static ComplianceVerdict Proven(ComplianceProof proof, string reason)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return new ComplianceVerdict(
            ComplianceLight.Green,
            reason,
            ComplianceEvidenceClass.OfficialProof,
            proof.Source,
            proof.Reference,
            proof.VerifiedAt,
            null);
    }

    internal static ComplianceVerdict InProgress(
        string reason,
        ComplianceEvidenceClass evidence = ComplianceEvidenceClass.Missing,
        OctorateHandoffTopic? topic = null) =>
        new(
            ComplianceLight.Yellow,
            reason,
            evidence,
            evidence == ComplianceEvidenceClass.ExternalVerificationRequired ? ComplianceEvidenceSources.Octorate : null,
            null,
            null,
            topic);

    internal static ComplianceVerdict AwaitingReplacementPhoto() =>
        InProgress(ComplianceReasonCodes.SelfieAwaited) with { NeedsAttention = false };

    /// <summary>Not proven yet, but nobody has to do anything: a sender outside the host is on it.</summary>
    internal ComplianceVerdict WithoutTask() => this with { NeedsAttention = false };

    internal static ComplianceVerdict ActionNeeded(
        string reason,
        ComplianceEvidenceClass evidence = ComplianceEvidenceClass.Missing,
        OctorateHandoffTopic? topic = null) =>
        new(
            ComplianceLight.Red,
            reason,
            evidence,
            evidence == ComplianceEvidenceClass.ExternalVerificationRequired ? ComplianceEvidenceSources.Octorate : null,
            null,
            null,
            topic);
}

/// <summary>One item of the compliance status: what it is about, the action to take, its target and its verdict.</summary>
/// <param name="Kind">What the item is about.</param>
/// <param name="Action">The cockpit action that fixes it. Target: the booking (<paramref name="BookingId"/>) or the property.</param>
/// <param name="PropertyId">The property the item belongs to (the target itself for a property item).</param>
/// <param name="BookingId">The stay, for an item about a stay; <c>null</c> for the others.</param>
/// <param name="Period">The month (<c>yyyy-MM</c>) of an ISTAT or tourist tax item; <c>null</c> otherwise.</param>
/// <param name="Label">What the cockpit calls it: the guest of the stay (as the other items do) or the name of the property.</param>
/// <param name="Verdict">The light, the reason and the evidence.</param>
/// <param name="DueAt">When it has to be done by (UTC), when something fixes it; <c>null</c> otherwise.</param>
public sealed record ComplianceStatusItem(
    ComplianceItemKind Kind,
    ComplianceCockpitAction Action,
    Guid PropertyId,
    Guid? BookingId,
    string? Period,
    string Label,
    ComplianceVerdict Verdict,
    DateTime? DueAt)
{
    /// <summary>The id of the target of the action: the stay when there is one, the property otherwise.</summary>
    public Guid TargetId => BookingId ?? PropertyId;
}

/// <summary>
/// What an evaluation looked at: the stays, the properties and the months. A To do is reconciled only against these, so what the evaluation
/// did not look at (a stay older than the lookback, a property outside the caller's reach) is never touched.
/// </summary>
/// <param name="BookingIds">The stays whose Alloggiati status was evaluated: the ones whose arrival day has come, within the lookback.</param>
/// <param name="IdentityBookingIds">The stays whose identity verification was evaluated: the ones arriving soon, while the verification is on.</param>
/// <param name="PropertyIds">The properties whose connection, credentials, rate and periods were evaluated.</param>
/// <param name="Periods">The months (<c>yyyy-MM</c>) of the ISTAT and tourist tax periods that were evaluated.</param>
/// <param name="BookingWindowStartUtc">
/// The first arrival day the Alloggiati status looks at (the lookback, <c>Compliance:StatusLookbackDays</c>); <c>null</c> when the evaluation has none.
/// A stay that arrived before it is not evaluated any more, and nobody chases its To do here.
/// </param>
/// <param name="ConnectionNotReadPropertyIds">
/// The properties whose police send of the channel manager was <b>not read</b> in this evaluation (over the limit of live reads of a call, no answer in
/// memory): they have no connection item, and that is not because the connection is fine, so their To do about the connection is left alone.
/// </param>
public sealed record ComplianceEvaluatedUniverse(
    IReadOnlySet<Guid> BookingIds,
    IReadOnlySet<Guid> IdentityBookingIds,
    IReadOnlySet<Guid> PropertyIds,
    IReadOnlySet<string> Periods,
    DateTime? BookingWindowStartUtc = null,
    IReadOnlySet<Guid>? ConnectionNotReadPropertyIds = null,
    IReadOnlySet<Guid>? PoliceNotificationPropertyIds = null)
{
    public static ComplianceEvaluatedUniverse None { get; } =
        new(new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<string>(StringComparer.Ordinal));
}

public sealed record ComplianceStatusResult(IReadOnlyList<ComplianceStatusItem> Items, ComplianceEvaluatedUniverse Evaluated)
{
    public static ComplianceStatusResult Empty { get; } = new([], ComplianceEvaluatedUniverse.None);
}

public static class ComplianceReasonCodes
{
    /// <summary>An archived proof exists (an Alloggiati receipt, an ISTAT proof, the tax receipts).</summary>
    public const string ReceiptArchived = "receipt_archived";

    public const string IdentityVerified = "identity_verified";

    public const string CinValid = "cin_valid";

    public const string AwaitingReceipt = "awaiting_receipt";

    public const string EntrustedToChannelManager = "entrusted_to_channel_manager";

    public const string ExternalVerificationRequired = "external_verification_required";

    public const string AlloggiatiSending = "alloggiati_sending";

    public const string SelfieAwaited = "selfie_awaited";

    public const string PeriodOpen = "period_open";

    public const string ConnectionUnverified = "connection_unverified";

    public const string EvidenceMissing = "evidence_missing";

    public const string DeadlineOverdue = "deadline_overdue";

    public const string ReceiptMissing = "receipt_missing";

    public const string ReceiptOfDayArchived = "receipt_of_day_archived";

    public const string AlloggiatiNotSent = "alloggiati_not_sent";

    public const string AlloggiatiFailed = "alloggiati_failed";

    public const string AlloggiatiIncomplete = "alloggiati_incomplete";

    public const string OverThirtyNightsNotSent = "over_thirty_nights_not_sent";

    public const string ShortStayAtRisk = "short_stay_at_risk";

    public const string ConnectionInactive = "connection_inactive";

    public const string IdentityMissing = "identity_missing";

    public const string OperatorDecisionRequired = "operator_decision_required";

    public const string MunicipalityRateMissing = "municipality_rate_missing";

    public const string CredentialsRefused = "credentials_refused";

    public const string CinMissing = "cin_missing";

    public const string CinInvalid = "cin_invalid";

    public const string ActivationIncomplete = "activation_incomplete";

    public const string GuestDataMissing = "guest_data_missing";

    public const string CheckoutDue = "checkout_due";

    public const string PropertyReadyNotConfirmed = "property_ready_not_confirmed";

    public const string ActionRequired = "action_required";

    public static IReadOnlyList<string> All { get; } =
    [
        ReceiptArchived, IdentityVerified, CinValid,
        AwaitingReceipt, EntrustedToChannelManager, ExternalVerificationRequired, AlloggiatiSending, SelfieAwaited, PeriodOpen, ConnectionUnverified,
        EvidenceMissing, DeadlineOverdue, ReceiptMissing, ReceiptOfDayArchived, AlloggiatiNotSent, AlloggiatiFailed, AlloggiatiIncomplete, OverThirtyNightsNotSent,
        ShortStayAtRisk, ConnectionInactive, IdentityMissing, OperatorDecisionRequired, MunicipalityRateMissing, CredentialsRefused, CinMissing,
        CinInvalid, ActivationIncomplete, GuestDataMissing, CheckoutDue, PropertyReadyNotConfirmed, ActionRequired,
    ];
}

/// <summary>The facts of the Alloggiati Web communication of one stay whose arrival day has come (a no-show owes none and is never asked).</summary>
public sealed record AlloggiatiFacts
{
    /// <summary>
    /// Who sends it. The channel manager only counts as the sender while the connector is on: otherwise nothing is entrusted to it and the
    /// host sends (the caller passes <see cref="ComplianceSenderType.Manual"/>).
    /// </summary>
    public required ComplianceSenderType Sender { get; init; }

    public required AlloggiatiWebStatus Status { get; init; }

    public required int StayNights { get; init; }

    public required DateTime DeadlineUtc { get; init; }

    public required DateTime NowUtc { get; init; }

    public required DateOnly TodayRome { get; init; }

    public bool GuestsEntrusted { get; init; }

    public DateTime? CommunicatedAt { get; init; }

    public ConnectionHealthState? Connection { get; init; }

    public ComplianceProof? Proof { get; init; }

    /// <summary>With <c>Features:HostTaskAutomation</c>: nobody is asked for the receipt of a communication an automatic sender makes.</summary>
    public bool AutomationOn { get; init; }

    /// <summary>The portal accepted the credentials kept in CasaZen, so the receipt of the day is downloaded without the host.</summary>
    public bool ReceiptDownloaded { get; init; }

    /// <summary>The receipt of the account for the day of the stay is archived. It lists no guest: it never proves this stay.</summary>
    public bool ReceiptOfDayArchived { get; init; }
}

public sealed record IdentityFacts
{
    public required DateTime ArrivalStartUtc { get; init; }

    public required DateTime NowUtc { get; init; }

    public required int RedHoursBeforeArrival { get; init; }

    public ComplianceProof? Proof { get; init; }

    public bool OperatorDecisionNeeded { get; init; }

    public bool ReplacementPhotoRequested { get; init; }
}

public sealed record ConnectionFacts
{
    public required ConnectionHealthState State { get; init; }

    public bool DeclaredByHost { get; init; }
}

public sealed record CredentialsFacts
{
    public bool? LastVerificationOk { get; init; }
}

public sealed record IstatFacts
{
    /// <summary>
    /// Who sends it: the Alloggiati sender (ISTAT follows Alloggiati), except where the channel manager does not cover the region, where the host does
    /// (<see cref="Casazen.Core.Regulatory.IstatRegionResolver.IstatSenderFor"/>). Only the channel manager makes it «held outside».
    /// </summary>
    public required ComplianceSenderType Sender { get; init; }

    public required DateOnly Today { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public int? DeadlineDay { get; init; }

    public ComplianceProof? Proof { get; init; }

    public ConnectionHealthState? Connection { get; init; }

    public bool AutomationOn { get; init; }
}

public sealed record TaxPeriodFacts
{
    public required DateOnly Today { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public ComplianceProof? Declaration { get; init; }

    public ComplianceProof? Payment { get; init; }
}

public sealed record ComplianceStayVerdict(ComplianceCockpitAction Action, ComplianceVerdict Verdict);

/// <summary>
/// The one place where a compliance light is decided (E03/F02/US01/T03, AC-NF52-2, AC-NF52-14): pure functions from facts to a verdict.
/// <b>Green only ever comes from a <see cref="ComplianceProof"/></b>: a rule that has none returns yellow or red, and nothing in the facts
/// (an Octorate handoff, the user coming back from it, a declaration, a connection that is active) can make an item green. Where the outcome is
/// held only by Octorate, the verdict is yellow with <see cref="ComplianceReasonCodes.ExternalVerificationRequired"/> and the handoff topic,
/// never an inferred success or failure; a deadline CasaZen owns can still make it red.
/// </summary>
public static class ComplianceLightRules
{
    public const int IdentityLookaheadDays = 7;

    /// <summary>Days the daily download has to find the receipt before the host is told: the portal keeps it for 30.</summary>
    public const int ReceiptDownloadGraceDays = 5;

    /// <summary>
    /// A stay of this many nights or fewer has the 6-hour term (<see cref="AlloggiatiTerms.IsShortStay"/>, which counts the same nights): the
    /// daily run of the channel manager does not cover it unless its guests were entrusted before the arrival.
    /// </summary>
    private const int ShortStayNights = 1;

    /// <summary>
    /// The Alloggiati Web communication of a stay. In order: a failure is red whatever else exists; an archived proof of the arrival day is
    /// green; a communication sent, entrusted or declared with no receipt is yellow until the day after and red from then on; a send the
    /// channel manager cannot make (over 30 nights, a connection that is not active, a short stay not entrusted) is red with the action to
    /// send by hand; guests entrusted to the channel manager are yellow within the deadline and red after it.
    /// </summary>
    public static ComplianceStayVerdict Alloggiati(AlloggiatiFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (AlloggiatiStatusRules.IsFailure(facts.Status))
            return new(ComplianceCockpitAction.ResolveAlloggiatiFailure, ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.AlloggiatiFailed));

        if (facts.Status == AlloggiatiWebStatus.PartiallyAccepted)
            return new(ComplianceCockpitAction.ResolveAlloggiatiFailure, ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.AlloggiatiIncomplete));

        if (facts.Proof is { } proof)
            return new(ComplianceCockpitAction.UploadAlloggiatiReceipt, ComplianceVerdict.Proven(proof, ComplianceReasonCodes.ReceiptArchived));

        var channelManager = facts.Sender == ComplianceSenderType.ChannelManager;
        var topic = channelManager ? OctorateHandoffTopic.Alloggiati : (OctorateHandoffTopic?)null;

        switch (facts.Status)
        {
            case AlloggiatiWebStatus.Sending:
                return new(ComplianceCockpitAction.UploadAlloggiatiReceipt, ComplianceVerdict.InProgress(ComplianceReasonCodes.AlloggiatiSending));

            case AlloggiatiWebStatus.ToVerify:
                return new(
                    ComplianceCockpitAction.UploadAlloggiatiReceipt,
                    ComplianceVerdict.InProgress(ComplianceReasonCodes.ExternalVerificationRequired, ComplianceEvidenceClass.ExternalVerificationRequired, OctorateHandoffTopic.Alloggiati));

            case AlloggiatiWebStatus.Inviato or AlloggiatiWebStatus.InviatoManualmente or AlloggiatiWebStatus.SentReceiptPending:
                var sentOn = RomeCalendar.DateInRome(facts.CommunicatedAt ?? facts.NowUtc);
                if (AwaitedWithoutTheHost(facts, sentOn, ComplianceReasonCodes.AwaitingReceipt, topic) is { } awaited)
                    return new(ComplianceCockpitAction.UploadAlloggiatiReceipt, awaited);

                return new(
                    ComplianceCockpitAction.UploadAlloggiatiReceipt,
                    facts.TodayRome > sentOn
                        ? ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.ReceiptMissing, topic: topic)
                        : ComplianceVerdict.InProgress(ComplianceReasonCodes.AwaitingReceipt, topic: topic));
        }

        if (channelManager)
        {
            if (facts.StayNights > AlloggiatiTerms.MaxStayDaysPerSchedina)
                return new(ComplianceCockpitAction.SendAlloggiatiManually, ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.OverThirtyNightsNotSent));

            if (facts.Connection == ConnectionHealthState.Inactive)
                return new(ComplianceCockpitAction.SendAlloggiatiManually, ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.ConnectionInactive));

            if (facts.GuestsEntrusted)
            {
                if (AwaitedWithoutTheHost(facts, RomeCalendar.DateInRome(facts.DeadlineUtc), ComplianceReasonCodes.EntrustedToChannelManager, topic) is { } entrusted)
                    return new(ComplianceCockpitAction.UploadAlloggiatiReceipt, entrusted);

                return new(
                    ComplianceCockpitAction.UploadAlloggiatiReceipt,
                    facts.NowUtc > facts.DeadlineUtc
                        ? ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.ReceiptMissing, topic: topic)
                        : ComplianceVerdict.InProgress(
                            ComplianceReasonCodes.EntrustedToChannelManager, ComplianceEvidenceClass.ExternalVerificationRequired, topic));
            }

            if (facts.StayNights <= ShortStayNights)
                return new(ComplianceCockpitAction.SendAlloggiatiManually, ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.ShortStayAtRisk));
        }

        return new(
            ComplianceCockpitAction.SendAlloggiati,
            ComplianceVerdict.ActionNeeded(facts.NowUtc > facts.DeadlineUtc ? ComplianceReasonCodes.DeadlineOverdue : ComplianceReasonCodes.AlloggiatiNotSent));
    }

    /// <summary>
    /// The verdict of a communication whose receipt the host is not asked for, or <c>null</c> when the host is: they sent it by hand and CasaZen cannot
    /// download the receipt, or the daily download did not find one in time, which is the only sign that the sender did not send.
    /// </summary>
    private static ComplianceVerdict? AwaitedWithoutTheHost(AlloggiatiFacts facts, DateOnly from, string waiting, OctorateHandoffTopic? topic)
    {
        if (!facts.AutomationOn || (facts.Sender == ComplianceSenderType.Manual && !facts.ReceiptDownloaded))
            return null;

        if (facts.ReceiptOfDayArchived)
            return ComplianceVerdict.InProgress(ComplianceReasonCodes.ReceiptOfDayArchived, topic: topic).WithoutTask();

        if (facts.ReceiptDownloaded && facts.TodayRome > from.AddDays(ReceiptDownloadGraceDays))
            return null;

        var evidence = waiting == ComplianceReasonCodes.EntrustedToChannelManager
            ? ComplianceEvidenceClass.ExternalVerificationRequired
            : ComplianceEvidenceClass.Missing;
        return ComplianceVerdict.InProgress(waiting, evidence, topic).WithoutTask();
    }

    public static ComplianceVerdict Identity(IdentityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.Proof is { } proof)
            return ComplianceVerdict.Proven(proof, ComplianceReasonCodes.IdentityVerified);

        if (facts.OperatorDecisionNeeded)
            return ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.OperatorDecisionRequired);

        if (facts.ReplacementPhotoRequested)
            return ComplianceVerdict.AwaitingReplacementPhoto();

        return facts.NowUtc >= facts.ArrivalStartUtc.AddHours(-Math.Max(0, facts.RedHoursBeforeArrival))
            ? ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.IdentityMissing)
            : ComplianceVerdict.InProgress(ComplianceReasonCodes.SelfieAwaited);
    }

    /// <summary>
    /// The police send of the channel manager of a property: red when Octorate says it does not send, yellow when CasaZen cannot tell and
    /// the host has not said it saw «Activated»; nothing when it is active (that is no proof of any communication, so never green here), when
    /// the host declared it, or when the host sends by hand.
    /// </summary>
    public static ComplianceVerdict? Connection(ConnectionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return facts.State switch
        {
            ConnectionHealthState.Inactive => ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.ConnectionInactive),
            ConnectionHealthState.Unknown when !facts.DeclaredByHost => ComplianceVerdict.InProgress(ComplianceReasonCodes.ConnectionUnverified),
            _ => null,
        };
    }

    /// <summary>The police credentials kept in CasaZen: red when the service refused them. Nothing otherwise.</summary>
    public static ComplianceVerdict? Credentials(CredentialsFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.LastVerificationOk == false ? ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.CredentialsRefused) : null;
    }

    /// <summary>
    /// The ISTAT communication of a closed month. A region without a deadline is «to define»: no item, never a guess. Green with the
    /// archived proof of the period; yellow until the region's deadline (when Octorate sends it, the outcome is Octorate's:
    /// <see cref="ComplianceReasonCodes.ExternalVerificationRequired"/> with the handoff topic); red after it.
    /// </summary>
    public static ComplianceVerdict? Istat(IstatFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.DeadlineDay is not { } day || day is < 1 or > 31)
            return null;

        if (facts.Proof is { } proof)
            return ComplianceVerdict.Proven(proof, ComplianceReasonCodes.ReceiptArchived);

        if (facts.AutomationOn && facts.Sender == ComplianceSenderType.ChannelManager && facts.Connection != ConnectionHealthState.Inactive)
        {
            return ComplianceVerdict.InProgress(
                ComplianceReasonCodes.ExternalVerificationRequired, ComplianceEvidenceClass.ExternalVerificationRequired, OctorateHandoffTopic.Istat).WithoutTask();
        }

        if (facts.Today > IstatDeadline(facts.PeriodStart, day))
            return ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.DeadlineOverdue);

        return facts.Sender == ComplianceSenderType.ChannelManager
            ? ComplianceVerdict.InProgress(
                ComplianceReasonCodes.ExternalVerificationRequired, ComplianceEvidenceClass.ExternalVerificationRequired, OctorateHandoffTopic.Istat)
            : ComplianceVerdict.InProgress(ComplianceReasonCodes.PeriodOpen);
    }

    /// <summary>The deadline of the ISTAT communication of the month starting on <paramref name="periodStart"/>: day <paramref name="day"/> of the next month (the last day if it has fewer).</summary>
    public static DateOnly IstatDeadline(DateOnly periodStart, int day)
    {
        var next = periodStart.AddMonths(1);
        return new DateOnly(next.Year, next.Month, Math.Min(Math.Max(day, 1), DateTime.DaysInMonth(next.Year, next.Month)));
    }

    public static ComplianceVerdict? TouristTaxPeriod(TaxPeriodFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var lastDay = facts.PeriodStart.AddMonths(1).AddDays(-1);
        if (facts.Today <= lastDay)
            return null;

        if (facts.Declaration is { } declaration && facts.Payment is { } payment)
        {
            var verifiedAt = declaration.VerifiedAt is { } d && payment.VerifiedAt is { } p ? (d > p ? d : p) : declaration.VerifiedAt ?? payment.VerifiedAt;
            return ComplianceVerdict.Proven(
                new ComplianceProof($"{declaration.Reference}+{payment.Reference}", ComplianceEvidenceSources.ManualUpload, verifiedAt),
                ComplianceReasonCodes.ReceiptArchived);
        }

        return facts.Declaration is not null || facts.Payment is not null
            ? ComplianceVerdict.InProgress(ComplianceReasonCodes.AwaitingReceipt)
            : ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.EvidenceMissing);
    }

    public static ComplianceVerdict? MunicipalityRate(bool rateKnown) =>
        rateKnown ? null : ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.MunicipalityRateMissing);

    /// <summary>The CIN of a property (computed, never stored): green when <see cref="CinFormat"/> says it is valid, red otherwise.</summary>
    public static ComplianceVerdict Cin(string? cin) =>
        CinFormat.GetStatus(cin) switch
        {
            CinStatus.Valid => ComplianceVerdict.Proven(
                new ComplianceProof($"cin:{CinFormat.Normalize(cin)}", ComplianceEvidenceSources.CinFormatCheck), ComplianceReasonCodes.CinValid),
            CinStatus.Invalid => ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.CinInvalid),
            _ => ComplianceVerdict.ActionNeeded(ComplianceReasonCodes.CinMissing),
        };

    /// <summary>
    /// The light of an item of the cockpit that exists today and is not computed from a proof (a property to activate, guest data to
    /// complete, a check-out, a turnover) or whose facts the status did not read: the host has something to do, so red, with the code that says
    /// what. Never green and never yellow without a reason.
    /// </summary>
    public static ComplianceVerdict OpenAction(ComplianceCockpitAction action) =>
        ComplianceVerdict.ActionNeeded(action switch
        {
            ComplianceCockpitAction.ActivateProperty => ComplianceReasonCodes.ActivationIncomplete,
            ComplianceCockpitAction.CompleteGuestCheckIn => ComplianceReasonCodes.GuestDataMissing,
            ComplianceCockpitAction.CheckOut => ComplianceReasonCodes.CheckoutDue,
            ComplianceCockpitAction.ConfirmPropertyReady => ComplianceReasonCodes.PropertyReadyNotConfirmed,
            ComplianceCockpitAction.SendAlloggiati => ComplianceReasonCodes.AlloggiatiNotSent,
            ComplianceCockpitAction.ResolveAlloggiatiFailure => ComplianceReasonCodes.AlloggiatiFailed,
            _ => ComplianceReasonCodes.ActionRequired,
        });

    public static string PeriodKey(DateOnly date) =>
        date.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
}
