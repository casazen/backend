using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.Services;

public sealed record PropertySupplierChoices(IReadOnlyList<SupplierProfile> Suppliers, IReadOnlySet<Guid>? HostOriginIds, IReadOnlyDictionary<Guid, double> Distances);

public interface ISupplierService
{
    /// <summary>
    /// Registers a new supplier org (SU-01). With an invite token the invite must be valid, unused and not expired, and
    /// is accepted only by a signed-in user whose account email is the invited one, for the invited comune; the invite
    /// is then used up. Without a token (self-serve) the comune must be a configured pilot comune and, when signed in,
    /// the email must be the account email. When <see cref="SupplierRegistration.UserId"/> is set the user is linked to
    /// the org; a user already linked to a supplier org gets that registration back. An anonymous self-serve
    /// registration gets a claim token (<see cref="SupplierRegistrationResult.Claim"/>, SU-02) instead: the account
    /// created afterwards links itself with <see cref="ClaimAsync"/>.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Codes <c>supplier_invite_invalid</c>, <c>supplier_invite_expired</c>, <c>supplier_invite_used</c>,
    /// <c>supplier_invite_login_required</c>, <c>supplier_invite_email_mismatch</c>,
    /// <c>supplier_invite_comune_mismatch</c>, <c>supplier_account_email_missing</c>,
    /// <c>supplier_account_email_mismatch</c>, <c>supplier_self_serve_unavailable</c>, <c>supplier_comune_not_pilot</c>.
    /// </exception>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Code <c>supplier_email_taken</c>: another supplier profile already has this email (trimmed, case-insensitive;
    /// SU-14). Its owner links it with <see cref="ClaimAsync"/>.
    /// </exception>
    Task<SupplierRegistrationResult> RegisterAsync(
        SupplierRegistration registration,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Links the signed-in user to a supplier profile registered anonymously (SU-02, A4-02), explicitly and never by an
    /// unverified email (A4-23, A1-13):
    /// <list type="bullet">
    /// <item>with <see cref="SupplierClaim.ClaimToken"/>: the token of that registration, unused by another account and
    /// not expired, and an account email equal to the profile email (the token proves the registrant);</item>
    /// <item>without a token: only when Auth0 verified the account email (<see cref="SupplierClaim.AccountEmailVerified"/>),
    /// the one profile with that email that no account holds yet (registrations whose token was lost or that predate
    /// SU-02).</item>
    /// </list>
    /// A user already linked to a supplier org gets it back (idempotent retry, e.g. after a failed Auth0 role sync).
    /// The caller assigns the Supplier role; this method only links the account.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Codes <c>supplier_account_email_missing</c>, <c>supplier_claim_invalid</c>, <c>supplier_claim_expired</c>,
    /// <c>supplier_claim_used</c>, <c>supplier_claim_email_mismatch</c>, <c>supplier_claim_email_unverified</c>,
    /// <c>supplier_claim_not_found</c>.
    /// </exception>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Codes <c>supplier_account_already_linked</c> (the caller holds another supplier org) and
    /// <c>supplier_claim_ambiguous</c> (several unclaimed profiles with the verified email).
    /// </exception>
    Task<SupplierClaimResult> ClaimAsync(SupplierClaim claim, CancellationToken cancellationToken = default);

    Task<SupplierInvitePreview> GetInviteAsync(string? inviteToken, CancellationToken cancellationToken = default);

    Task<SupplierProfile?> GetProfileAsync(Guid orgId, CancellationToken cancellationToken = default);

    /// <summary>Updates mutable profile fields. Returns the updated profile or null if not found.</summary>
    /// <remarks>
    /// <paramref name="comuni"/> is the free text of the supplier (kept as written); <paramref name="comuneIstatCodes"/> the
    /// comuni chosen from the official ISTAT list (SU-04): when sent it replaces the stored ones, when <c>null</c> they stay.
    /// </remarks>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Code <c>invalid_service_category</c>: one of <paramref name="categories"/> is not a
    /// <see cref="Casazen.Core.Suppliers.ServiceCategories"/> code. Codes <c>comuni_dataset_unavailable</c> (the official list is
    /// not imported), <c>comune_istat_unknown</c> (a code that is not an active comune of it), <c>comuni_too_many</c>:
    /// <paramref name="comuneIstatCodes"/>. <paramref name="currency"/> (EUR or CHF; omitted keeps it) is <c>supplier_currency_invalid</c> when it is neither, and
    /// <c>supplier_currency_locked</c> when the supplier has requests or orders that are not over: nothing is converted, so the currency changes only between jobs. With <c>Features:SupplierCoverageAreas</c> off, a non-empty
    /// <paramref name="coverageRegions"/> or <paramref name="coverageRadiusAreas"/> is <c>coverage_areas_disabled</c>; on, an unknown region
    /// is <c>coverage_region_unknown</c>, a radius outside 1-200 km <c>coverage_radius_invalid</c>, more than ten radii
    /// <c>coverage_radius_too_many</c>, and the centre of a radius must be an active comune of the list.
    /// </exception>
    Task<SupplierProfile?> UpdateProfileAsync(
        Guid orgId,
        string? legalName,
        string? vatNumber,
        string? phone,
        IEnumerable<string>? categories,
        IEnumerable<string>? comuni,
        string? bio,
        IEnumerable<string>? photoUrls,
        CancellationToken cancellationToken = default,
        IEnumerable<string>? comuneIstatCodes = null,
        IEnumerable<string>? coverageRegions = null,
        IReadOnlyCollection<SupplierRadiusArea>? coverageRadiusAreas = null,
        string? currency = null,
        bool? acceptsEurAndChfCleaning = null);

    Task<SupplierActivationState?> GetActivationAsync(Guid orgId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the wizard step (1-5) the supplier reached so that it resumes there from any device. 422
    /// <c>validation_error</c> outside 1-5.
    /// </summary>
    Task SetActivationStepAsync(Guid orgId, int step, CancellationToken cancellationToken = default);

    Task<SupplierProfile> CompleteActivationAsync(
        Guid orgId,
        bool tosAccepted,
        string? tosVersion,
        string userId,
        string? clientIpAddress,
        CancellationToken cancellationToken = default);

    Task<SupplierProfile> AcceptTosAsync(
        Guid orgId,
        string? tosVersion,
        string userId,
        string? clientIpAddress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The slug of the supplier's public showcase (SU-13): the stored one, or, for an <see cref="SupplierStatus.Active"/>
    /// profile without one (activated before SU-13), a new one generated from the business name
    /// (<see cref="Casazen.Core.Suppliers.SupplierShowcaseSlug"/>), unique, never changed afterwards. Null for a profile
    /// that was never activated (nothing public to link) and for an org without a profile.
    /// </summary>
    Task<string?> EnsureShowcaseSlugAsync(Guid orgId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<(DateOnly Date, bool Available)>> GetAvailabilityAsync(
        Guid orgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default);

    Task<int> UpdateAvailabilityAsync(
        Guid orgId,
        IEnumerable<(DateOnly Date, bool Available)> entries,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns <see cref="SupplierStatus.Active"/> suppliers matched by ISTAT code when known, otherwise by comune name (AC6). With a
    /// <paramref name="category"/> only suppliers that declared that category code are returned (a supplier without
    /// categories matches no category).
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Code <c>invalid_service_category</c>: <paramref name="category"/> is not a
    /// <see cref="Casazen.Core.Suppliers.ServiceCategories"/> code.
    /// </exception>
    Task<IReadOnlyList<SupplierProfile>> GetActiveByComuneAsync(
        Casazen.Core.Suppliers.ComuneTarget target,
        string? category,
        CancellationToken cancellationToken = default);

    Task<PropertySupplierChoices> GetActiveForPropertyAsync(Guid hostOrgId, Guid propertyId,
        IReadOnlyCollection<Casazen.Core.Suppliers.ComuneTarget> targets, string? category, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetActiveForPropertyAsync"/> for a request made for no property: the host's own suppliers, whatever properties they were
    /// assigned to, and the marketplace, in the currency of the org's requests.
    /// </summary>
    Task<PropertySupplierChoices> GetActiveForOrgAsync(Guid hostOrgId,
        IReadOnlyCollection<Casazen.Core.Suppliers.ComuneTarget> targets, string? category, CancellationToken cancellationToken = default);

    Task<PropertySupplierChoices> GetActiveByComuniAsync(
        IReadOnlyCollection<Casazen.Core.Suppliers.ComuneTarget> targets,
        string? category,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The suppliers of <see cref="GetActiveByComuniAsync"/> for the comuni of every short-rent property of <paramref name="hostOrgId"/>: the
    /// place of a request made for no property is the org's own area.
    /// </summary>
    Task<PropertySupplierChoices> GetActiveForOrgComuniAsync(
        Guid hostOrgId,
        string? category,
        CancellationToken cancellationToken = default);

    /// <summary>Creates an admin invite record. Returns the generated invite id.</summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Code <c>invalid_service_category</c>: one of <paramref name="categories"/> is not a
    /// <see cref="Casazen.Core.Suppliers.ServiceCategories"/> code.
    /// </exception>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Code <c>supplier_email_taken</c>: a supplier profile already has this email, so the invite could never be
    /// accepted (SU-14).
    /// </exception>
    Task<SupplierInvite> CreateInviteAsync(
        string email,
        string comuneCode,
        IEnumerable<string>? categories,
        string? message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invite of a host that wants <paramref name="email"/> among its trusted suppliers (bug #977): the same invite, token, email
    /// and registration page as an admin invite, plus the inviting org and the properties. The comune is the one of the
    /// properties (the assigned ones first) when the official list knows it, otherwise the supplier picks it while registering.
    /// Unlike an admin invite, the email may already have a supplier profile: its owner accepts by signing in with that email,
    /// and accepting adds the relation instead of a new profile. The caller checks that the properties are the org's.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Code <c>duplicate_invite</c>: this org already has a pending invite for the email.
    /// </exception>
    Task<SupplierInvite> CreateTrustedSupplierInviteAsync(
        Guid hostOrgId,
        string email,
        IReadOnlyCollection<Guid> propertyIds,
        CancellationToken cancellationToken = default,
        SupplierInviteIdentity? identity = null);

    Task<IReadOnlyList<SupplierIdentityReview>> ListIdentityReviewsAsync(int page, CancellationToken cancellationToken);
    Task ResolveIdentityReviewAsync(Guid inviteId, string decision, Guid? supplierOrgId, string actor, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves the caller's supplier org, provisioning org + profile when a Supplier user has none yet.
    /// Supports dual-role users whose <c>User.OrgId</c> points at a host org. The org comes only from the user's own
    /// link (<c>User.SupplierOrgId</c>, or <c>User.OrgId</c> of a supplier org): never from the email, which the
    /// token does not prove (A4-23, A1-13); an existing profile is joined through an invite or <see cref="ClaimAsync"/>.
    /// <paramref name="email"/> only fills the contact of a provisioned profile.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Code <c>supplier_email_taken</c>: a profile would have to be provisioned, but another profile already has the
    /// email (SU-14). The account links that profile with <see cref="ClaimAsync"/> instead of getting a duplicate.
    /// </exception>
    Task<Guid?> GetOrProvisionSupplierOrgIdAsync(
        string userId,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Admin repair of supplier profiles (SU-14, A4-22), in one transaction under an advisory lock. Idempotent.
    /// <list type="number">
    /// <item>Profiles with the same email (trimmed, case-insensitive; blank emails are never merged) are merged into one
    /// keeper: the active profile, then the one with linked accounts, then the oldest. Service requests, availability
    /// (the keeper's day wins), categories, comuni, accounts (<c>User.SupplierOrgId</c>, <c>User.OrgId</c>) and devices
    /// move to the keeper, then the duplicate profile and org are deleted (the org is kept, without its supplier
    /// profile, when it also holds host data). A group with a suspended profile, or with profiles held by several
    /// accounts, is not merged: it is reported as a manual intervention.</item>
    /// <item>Accounts whose <c>SupplierOrgId</c> points to a deleted org are unlinked; accounts whose <c>OrgId</c> is a
    /// supplier org get the matching <c>SupplierOrgId</c>.</item>
    /// <item>Profiles held by no account are only reported: nothing is ever linked by email (A4-23). Accounts with the
    /// same email are listed as a manual intervention (the supplier links the profile with the claim, SU-02).</item>
    /// </list>
    /// With <paramref name="dryRun"/> every step runs and is reported, then the transaction is rolled back.
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException">
    /// Code <c>supplier_maintenance_conflict</c>: a concurrent change stopped the run (nothing was saved; retry).
    /// </exception>
    Task<FixOrphanedSupplierOrgsReport> FixOrphanedSupplierOrgsAsync(
        bool dryRun,
        CancellationToken cancellationToken = default);

    Task<SupplierDashboard> GetDashboardStatsAsync(Guid orgId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates calendar sync settings for a supplier profile. Self-contained save — does not
    /// depend on <see cref="UpdateProfileAsync"/> side-effects. An iCal URL leaves the sync state
    /// <see cref="SupplierCalendarSyncStatus.Syncing"/>: the caller queues its first sync in a Hangfire job (SU-15).
    /// </summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainRuleException">
    /// Code <c>ical_invalid_url</c>: <paramref name="icalFeedUrl"/> is not an external https URL the server may download.
    /// </exception>
    Task<SupplierProfile?> UpdateCalendarSyncAsync(
        Guid orgId,
        CalendarSyncType syncType,
        string? icalFeedUrl,
        string? calendarSyncError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stored category values that are not <see cref="Casazen.Core.Suppliers.ServiceCategories"/> codes, across every
    /// org (platform admin report, SU-03): values the migration <c>NormalizeServiceCategories</c> could not map are
    /// kept, never deleted, and listed here until someone fixes them.
    /// </summary>
    Task<IReadOnlyList<UnmappedServiceCategory>> GetUnmappedCategoriesAsync(CancellationToken cancellationToken = default);
}

public record UnmappedServiceCategory(string Source, Guid Id, string Value);

/// <param name="Id">One of <see cref="Casazen.Core.Suppliers.SupplierActivation.Steps"/>.</param>
/// <param name="Status"><c>completed</c> or <c>pending</c>.</param>
/// <param name="Blocker">Stable code of the first requirement missing (<see cref="Casazen.Core.Suppliers.SupplierActivation.Blockers"/>); the client translates it.</param>
/// <param name="Required">False for a step that never blocks the activation (showcase photos).</param>
public record ActivationStep(string Id, string Status, string? Blocker = null, bool Required = true);

public record SupplierActivationState(IReadOnlyList<ActivationStep> Steps, int CurrentStep, SupplierTosState Tos);

/// <param name="CurrentVersion">Terms of Service version in force (<c>Legal:Documents:Tos:Version</c>).</param>
/// <param name="AcceptedVersion">Version the supplier accepted; null when it never accepted or accepted before versions were recorded.</param>
/// <param name="ReacceptanceRequired">The supplier accepted something other than the current version (or an unrecorded one).</param>
/// <param name="BlocksActions">The accepted version is recorded and no longer current: take, complete and reject are refused until the supplier accepts the current one.</param>
public record SupplierTosState(
    string CurrentVersion,
    string? AcceptedVersion,
    DateTime? AcceptedAt,
    bool ReacceptanceRequired,
    bool BlocksActions);

public record SupplierInvite(Guid InviteId, DateTime ExpiresAt);

public sealed record SupplierInviteIdentity(string? VatNumber, string? FiscalCode, string? Phone);
public sealed record SupplierIdentityCandidate(Guid SupplierOrgId, string Name, string Email, IReadOnlyList<string> MatchedBy);
public sealed record SupplierIdentityReview(Guid Id, string HostName, string Email, SupplierInviteIdentity Supplied,
    DateTime ExpiresAt, IReadOnlyList<SupplierIdentityCandidate> Candidates);

public record SupplierRegistrationResult(Org Org, SupplierProfile Profile, SupplierClaimTicket? Claim = null);

public record SupplierClaimTicket(string Token, DateTime ExpiresAt);

/// <summary>
/// A claim request of the signed-in user <paramref name="UserId"/> (Auth0 <c>sub</c>). <paramref name="AccountEmail"/>
/// is the account email from the access token or Auth0; <paramref name="AccountEmailVerified"/> is Auth0's
/// <c>email_verified</c> for it (needed only without <paramref name="ClaimToken"/>).
/// </summary>
public record SupplierClaim(string UserId, string? AccountEmail, bool AccountEmailVerified, string? ClaimToken);

public record SupplierClaimResult(Guid OrgId, bool NewlyLinked);

public record SupplierRegistration(
    string Email,
    string LegalName,
    string Phone,
    string ComuneCode,
    string? InviteToken = null,
    string? UserId = null,
    string? AccountEmail = null);

public record SupplierInvitePreview(
    string Email,
    string ComuneCode,
    string? ComuneName,
    IReadOnlyList<string> Categories,
    DateTime ExpiresAt);

public record SupplierDashboard(
    int ProfileCompletionPercent,
    string Status,
    double AvailabilityRate,
    string CalendarSyncType,
    string? IcalFeedUrl,
    DateTime? CalendarLastSyncAt,
    string? CalendarSyncError,
    string CalendarSyncStatus,
    DateTime LastUpdated,
    bool ExportEnabled = false,
    DateTime? ExportReadAt = null);

/// <summary>Outcome of <see cref="ISupplierService.FixOrphanedSupplierOrgsAsync"/>. Ids and counts only, no personal data.</summary>
/// <param name="DryRun">True when nothing was saved.</param>
/// <param name="ProfilesScanned">Supplier profiles at the start of the run.</param>
/// <param name="DuplicateGroups">Emails used by more than one profile.</param>
/// <param name="Merges">One entry per duplicate profile merged into its keeper.</param>
/// <param name="DanglingLinksCleared">Accounts whose <c>SupplierOrgId</c> pointed to a deleted org (now unlinked).</param>
/// <param name="SupplierLinksBackfilled">Accounts whose <c>OrgId</c> is a supplier org that got the matching <c>SupplierOrgId</c>.</param>
/// <param name="OrphanProfiles">Profiles held by no account and with no account of the same email: left for their claim.</param>
/// <param name="ManualInterventions">Cases the repair does not decide alone; nothing was changed for them.</param>
public record FixOrphanedSupplierOrgsReport(
    bool DryRun,
    int ProfilesScanned,
    int DuplicateGroups,
    IReadOnlyList<SupplierDuplicateMerge> Merges,
    IReadOnlyList<string> DanglingLinksCleared,
    IReadOnlyList<string> SupplierLinksBackfilled,
    IReadOnlyList<Guid> OrphanProfiles,
    IReadOnlyList<SupplierManualIntervention> ManualInterventions);

/// <summary>A duplicate supplier profile merged into (or, in a dry run, to be merged into) its keeper.</summary>
/// <param name="DuplicateOrgDeleted">
/// False when the duplicate org also holds host data (properties, consents, ...): only its supplier profile is removed.
/// </param>
/// <param name="ServiceListingsMoved">
/// Services of the duplicate's price catalog (SP-02) that moved to the keeper, the deleted ones too (a slug the keeper
/// already uses gets the next free suffix).
/// </param>
/// <param name="AgendaRowsMoved">
/// Rows of the duplicate's agenda (SP-03) that moved to the keeper: its time off, blocks and extra openings, and its
/// weekly hours and settings when the keeper had none (the keeper's own stay as they are).
/// </param>
/// <param name="ShowcaseRowsMoved">
/// Rows of the duplicate's public showcase (SP-10) that went to the keeper: its showcase requests (whose <c>OrgId</c> is the
/// supplier org itself, so it moves with the supplier) and its private customers; a customer the keeper already has (the same
/// e-mail) is merged into the keeper's, with its requests. The duplicate's holds are dropped, not moved: they wait for the
/// customer's e-mail check for 30 minutes and would only collide with the keeper's.
/// </param>
public record SupplierDuplicateMerge(
    Guid KeeperOrgId,
    Guid DuplicateOrgId,
    int ServiceRequestsMoved,
    int AvailabilityDaysMoved,
    int AvailabilityDaysDropped,
    IReadOnlyList<string> CategoriesAdded,
    IReadOnlyList<string> ComuniAdded,
    int SupplierLinksMoved,
    int OrgMembersMoved,
    int DevicesMoved,
    bool DuplicateOrgDeleted,
    int ServiceListingsMoved = 0,
    int AgendaRowsMoved = 0,
    int ShowcaseRowsMoved = 0);

public record SupplierManualIntervention(string Code, IReadOnlyList<Guid> OrgIds, IReadOnlyList<string> UserIds);
