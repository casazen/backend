using System.Data;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Http;
using Casazen.Infrastructure.ServiceRequests.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Casazen.Infrastructure.Services;

public partial class SupplierService(
    AppDbContext db,
    IEmailQueue emailQueue,
    PublicSiteLinks publicSiteLinks,
    ISafeExternalHttpClient externalHttpClient,
    ISupplierPilotComuni pilotComuni,
    IComuneDirectory comuneDirectory,
    ISupplierComuneMatcher comuneMatcher,
    ILegalDocumentService legalDocuments,
    ILogger<SupplierService> logger,
    IFeatureFlags? featureFlags = null) : ISupplierService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<SupplierRegistrationResult> RegisterAsync(
        SupplierRegistration registration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var email = registration.Email.Trim();
        var comuneCode = registration.ComuneCode.Trim();
        var userId = registration.UserId;
        var accountEmail = registration.AccountEmail?.Trim();

        string? tokenHash = null;
        if (!string.IsNullOrEmpty(registration.InviteToken))
        {
            if (!SupplierInviteTokens.TryNormalize(registration.InviteToken, out var token))
                throw InviteInvalid();
            tokenHash = SupplierInviteTokens.Hash(token);

            if (userId is null)
                throw new DomainRuleException("supplier_invite_login_required", "SupplierInviteLoginRequired");
        }

        if (userId is not null && string.IsNullOrEmpty(accountEmail))
            throw new DomainRuleException("supplier_account_email_missing", "SupplierAccountEmailMissing");

        var locks = new List<(PostgresAdvisoryLocks.Scope, string)>();
        if (userId is not null)
            locks.Add((PostgresAdvisoryLocks.Scope.OrgProvisioningUser, userId));
        if (tokenHash is not null)
            locks.Add((PostgresAdvisoryLocks.Scope.SupplierInvite, tokenHash));
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, locks.ToArray());

        User? user = null;
        if (userId is not null)
        {
            user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (user is not null)
            {
                var existing = await TryGetExistingSupplierRegistrationAsync(user, cancellationToken);
                if (existing is not null)
                {
                    if (tokenHash is not null)
                        await AcceptHostInviteOfRegisteredSupplierAsync(tokenHash, accountEmail, existing.Value.Org.Id, cancellationToken);

                    logger.LogInformation(
                        "User {UserId} is already linked to supplier org {OrgId}; returning existing registration",
                        userId,
                        existing.Value.Org.Id);
                    if (transaction is not null)
                        await transaction.CommitAsync(cancellationToken);
                    return new SupplierRegistrationResult(existing.Value.Org, existing.Value.Profile);
                }
            }
        }

        SupplierInviteRecord? invite = null;
        if (tokenHash is not null)
        {
            invite = await db.SupplierInviteRecords.FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);
            EnsureInviteUsable(invite);

            if (!EmailsMatch(invite!.Email, accountEmail) || !EmailsMatch(invite.Email, email))
                throw new DomainRuleException("supplier_invite_email_mismatch", "SupplierInviteEmailMismatch");
            if (!string.IsNullOrWhiteSpace(invite.ComuneCode)
                && !await IsSameComuneAsync(invite.ComuneCode, comuneCode, cancellationToken))
                throw new DomainRuleException("supplier_invite_comune_mismatch", "SupplierInviteComuneMismatch");

            email = invite.Email.Trim();
            if (!string.IsNullOrWhiteSpace(invite.ComuneCode))
                comuneCode = invite.ComuneCode.Trim();
            invite.IsUsed = true;
        }
        else
        {
            if (userId is not null && !EmailsMatch(accountEmail, email))
                throw new DomainRuleException("supplier_account_email_mismatch", "SupplierAccountEmailMismatch");

            if (!await pilotComuni.IsSelfServeEnabledAsync(cancellationToken))
            {
                logger.LogWarning(
                    "Supplier self-serve registration refused: no pilot comune configured or none found in the official list (Suppliers__PilotComuni)");
                throw new DomainRuleException("supplier_self_serve_unavailable", "SupplierSelfServeUnavailable");
            }

            var pilot = await pilotComuni.FindAsync(comuneCode, cancellationToken)
                ?? throw new DomainRuleException("supplier_comune_not_pilot", "SupplierComuneNotPilot");
            comuneCode = pilot.Code.Trim();
        }

        // One profile per email (SU-14, A4-22): a second registration would create the duplicate that fix-orphaned had
        // to merge. The unique index is the guarantee under concurrency (23505 below); this check answers early.
        // An invitation bound to a known organization must still be accepted by that organization after a change of contact.
        if (invite?.IdentifiedSupplierOrgId != null || await IsSupplierEmailTakenAsync(email, cancellationToken))
            throw SupplierEmailTaken();

        var slug = $"supplier-{Guid.NewGuid():N}"[..30];
        var org = new Org
        {
            Name = registration.LegalName,
            Slug = slug,
            DisplayName = registration.LegalName,
            ContactEmail = email,
            OrgType = OrgType.Supplier,
        };
        db.Orgs.Add(org);

        var profile = new SupplierProfile
        {
            OrgId = org.Id,
            Email = email,
            LegalName = registration.LegalName,
            Phone = registration.Phone,
            ComuniJson = JsonSerializer.Serialize(new[] { comuneCode }, JsonOpts),
        };
        if (await comuneDirectory.FindByIstatCodeAsync(comuneCode, activeOnly: true, cancellationToken) is { } listed)
            profile.ComuneIstatCodesJson = JsonSerializer.Serialize(new[] { listed.IstatCode }, JsonOpts);
        if (!string.IsNullOrWhiteSpace(invite?.CategoriesJson))
            profile.CategoriesJson = invite.CategoriesJson;

        // Anonymous self-serve (an invite always needs a signed-in account): nobody can be linked now. The response
        // carries a claim token that the account created afterwards presents to ClaimAsync (SU-02, A4-02); the profile
        // is never joined by email alone (A4-23).
        SupplierClaimTicket? claimTicket = null;
        if (userId is null)
        {
            var claimToken = SupplierClaimTokens.Generate();
            claimTicket = new SupplierClaimTicket(claimToken, DateTime.UtcNow.Add(SupplierClaimTokens.Validity));
            profile.ClaimTokenHash = SupplierClaimTokens.Hash(claimToken);
            profile.ClaimTokenExpiresAt = claimTicket.ExpiresAt;
        }

        db.SupplierProfiles.Add(profile);

        if (invite?.InvitedByOrgId is Guid invitingOrgId)
            await AddTrustedSupplierAsync(invitingOrgId, org.Id, invite, cancellationToken);

        // Link the authenticated user to the new org so subsequent supplier endpoint
        // calls resolve the org via User.SupplierOrgId instead of falling back to
        // email lookup or auto-provisioning a duplicate.
        if (user is not null)
        {
            user.SupplierOrgId = org.Id;
            user.UpdatedAt = DateTime.UtcNow;
            logger.LogInformation("Linked user {UserId} to supplier org {OrgId} during registration", userId, org.Id);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (SupplierProfileEmailIndex.IsViolation(ex))
        {
            throw SupplierEmailTaken();
        }

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        if (invite is not null)
        {
            logger.LogInformation(
                "Supplier org {OrgId} registered for {MaskedEmail} by accepting invite {InviteId} (inviting org {InvitingOrgId})",
                org.Id, LogRedaction.MaskEmail(email), invite.Id, invite.InvitedByOrgId);
        }
        else
        {
            logger.LogInformation(
                "Supplier org {OrgId} self-registered for {MaskedEmail} ({Mode})",
                org.Id,
                LogRedaction.MaskEmail(email),
                claimTicket is null ? "signed in, linked" : "anonymous, claim token issued");
        }

        return new SupplierRegistrationResult(org, profile, claimTicket);
    }

    /// <summary>
    /// A supplier already linked to its org opens the link of a host's invite (#977): the invite, still usable and for the
    /// account's email, adds the relation with the inviting host and is used up (saved here, in the caller's transaction). The
    /// link of an admin invite changes nothing: the account is a supplier already.
    /// </summary>
    private async Task AcceptHostInviteOfRegisteredSupplierAsync(
        string tokenHash,
        string? accountEmail,
        Guid supplierOrgId,
        CancellationToken cancellationToken)
    {
        var invite = await db.SupplierInviteRecords.FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);
        if (invite?.InvitedByOrgId is not Guid invitingOrgId)
            return;

        EnsureInviteUsable(invite);
        var profileEmail = await db.SupplierProfiles.Where(p => p.OrgId == supplierOrgId)
            .Select(p => p.Email).SingleAsync(cancellationToken);
        if (!EmailsMatch(invite.Email, accountEmail) || !EmailsMatch(invite.Email, profileEmail) ||
            invite.IdentifiedSupplierOrgId is { } matched && matched != supplierOrgId)
            throw new DomainRuleException("supplier_invite_email_mismatch", "SupplierInviteEmailMismatch");

        await AddTrustedSupplierAsync(invitingOrgId, supplierOrgId, invite, cancellationToken);
        invite.IsUsed = true;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Supplier org {OrgId} accepted invite {InviteId}: trusted supplier of org {InvitingOrgId}",
            supplierOrgId, invite.Id, invitingOrgId);
    }

    /// <summary>
    /// Stages the relation of a host with one of its trusted suppliers, unless the host has it already; the caller saves. The
    /// caller is the supplier, so the host's relations are read outside the tenant filter.
    /// </summary>
    private async Task AddTrustedSupplierAsync(
        Guid hostOrgId,
        Guid supplierOrgId,
        SupplierInviteRecord invite,
        CancellationToken cancellationToken)
    {
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken,
            PostgresAdvisoryLocks.TrustedSupplierRelation(hostOrgId, supplierOrgId));
        var relations = db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(t => t.OrgId == hostOrgId);
        var previous = await db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter, AppDbContext.TrustedSupplierActiveFilter])
            .Where(t => t.OrgId == hostOrgId && t.SupplierOrgId == supplierOrgId)
            .OrderBy(t => t.RemovedAt != null).ThenBy(t => t.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (previous is not null)
        {
            if (previous.RemovedAt is not null)
            {
                previous.RemovedAt = null;
                previous.AssignedPropertyIds = invite.AssignedPropertyIds?.Distinct().ToList() ?? [];
                previous.VisibleInMarketplace = false;
                previous.DelegatedAccessEnabled = false;
            }
            if (invite.DelegatedAccessRequested && !previous.DelegatedAccessEnabled)
            {
                previous.DelegatedAccessEnabled = true;
                previous.DelegatedAccessChangedAt = DateTime.UtcNow;
            }
            return;
        }

        var hostOrigin = invite.HostOriginAtInvitation ?? !await db.SupplierProfiles.AnyAsync(p => p.OrgId == supplierOrgId &&
            (p.GuestPortalMarketplaceFirstPublishedAt <= invite.CreatedAt ||
             (p.GuestPortalMarketplaceFirstPublishedAt == null && p.GuestPortalMarketplaceEnabled)), cancellationToken);
        var lastPriority = await relations.MaxAsync(t => (int?)t.Priority, cancellationToken);
        db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = hostOrgId,
            SupplierOrgId = supplierOrgId,
            HostOrigin = hostOrigin,
            AssignedPropertyIds = invite.AssignedPropertyIds?.Distinct().ToList() ?? [],
            Priority = (lastPriority ?? -1) + 1,
            DelegatedAccessEnabled = invite.DelegatedAccessRequested,
            DelegatedAccessChangedAt = invite.DelegatedAccessRequested ? DateTime.UtcNow : null,
            CreatedAt = DateTime.UtcNow,
        });
    }

    public async Task<SupplierClaimResult> ClaimAsync(SupplierClaim claim, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var userId = claim.UserId;
        var accountEmail = claim.AccountEmail?.Trim();

        string? tokenHash = null;
        if (!string.IsNullOrWhiteSpace(claim.ClaimToken))
        {
            if (!SupplierClaimTokens.TryNormalize(claim.ClaimToken, out var token))
                throw ClaimInvalid();
            tokenHash = SupplierClaimTokens.Hash(token);
        }

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.OrgProvisioningUser, userId));

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        // A repeated claim (double submit, retry after a failed Auth0 role sync) gets the org already linked.
        if (user is not null)
        {
            var existing = await TryGetExistingSupplierRegistrationAsync(user, cancellationToken);
            if (existing is not null)
            {
                var linkedOrgId = existing.Value.Org.Id;
                if (tokenHash is not null)
                {
                    var tokenOrgId = await db.SupplierProfiles.AsNoTracking()
                        .Where(sp => sp.ClaimTokenHash == tokenHash)
                        .Select(sp => (Guid?)sp.OrgId)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (tokenOrgId is Guid otherOrgId && otherOrgId != linkedOrgId)
                        throw new DomainConflictException("supplier_account_already_linked", "SupplierAccountAlreadyLinked");
                }

                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
                return new SupplierClaimResult(linkedOrgId, NewlyLinked: false);
            }
        }

        if (string.IsNullOrEmpty(accountEmail))
            throw new DomainRuleException("supplier_account_email_missing", "SupplierAccountEmailMissing");
        if (user is null)
            throw new InvalidOperationException($"User {userId} must exist before claiming a supplier profile.");

        SupplierProfile profile;
        string method;
        if (tokenHash is not null)
        {
            profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.ClaimTokenHash == tokenHash, cancellationToken)
                ?? throw ClaimInvalid();
            await LockSupplierClaimAsync(profile.OrgId, cancellationToken);

            if (!await db.SupplierProfiles.AsNoTracking().AnyAsync(sp => sp.OrgId == profile.OrgId, cancellationToken))
                throw ClaimInvalid();

            if (await IsSupplierProfileHeldAsync(profile.OrgId, cancellationToken))
                throw new DomainRuleException("supplier_claim_used", "SupplierClaimUsed");
            if (profile.ClaimTokenExpiresAt is not DateTime expiresAt || expiresAt <= DateTime.UtcNow)
                throw new DomainRuleException("supplier_claim_expired", "SupplierClaimExpired");
            if (!EmailsMatch(profile.Email, accountEmail))
                throw new DomainRuleException("supplier_claim_email_mismatch", "SupplierClaimEmailMismatch");
            method = "claim token";
        }
        else
        {
            if (!claim.AccountEmailVerified)
                throw new DomainRuleException("supplier_claim_email_unverified", "SupplierClaimEmailUnverified");

            var normalizedEmail = accountEmail.ToLowerInvariant();
            var candidates = await db.SupplierProfiles.AsNoTracking()
                .Where(sp => sp.Email.ToLower() == normalizedEmail
                             && !db.Users.Any(u => u.SupplierOrgId == sp.OrgId || u.OrgId == sp.OrgId))
                .OrderBy(sp => sp.CreatedAt)
                .Select(sp => sp.OrgId)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0)
                throw new DomainRuleException("supplier_claim_not_found", "SupplierClaimNotFound");
            if (candidates.Count > 1)
                throw new DomainConflictException("supplier_claim_ambiguous", "SupplierClaimAmbiguous");

            await LockSupplierClaimAsync(candidates[0], cancellationToken);
            profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == candidates[0], cancellationToken)
                ?? throw new DomainRuleException("supplier_claim_not_found", "SupplierClaimNotFound");
            if (await IsSupplierProfileHeldAsync(profile.OrgId, cancellationToken))
                throw new DomainRuleException("supplier_claim_used", "SupplierClaimUsed");
            method = "verified email";
        }

        user.SupplierOrgId = profile.OrgId;
        user.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "User {UserId} claimed supplier org {OrgId} with a {ClaimMethod}", userId, profile.OrgId, method);
        return new SupplierClaimResult(profile.OrgId, NewlyLinked: true);
    }

    private static DomainRuleException ClaimInvalid() =>
        new("supplier_claim_invalid", "SupplierClaimInvalid");

    private async Task LockSupplierClaimAsync(Guid supplierOrgId, CancellationToken cancellationToken)
    {
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.SupplierClaim, supplierOrgId.ToString("N")));
    }

    private Task<bool> IsSupplierProfileHeldAsync(Guid supplierOrgId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().AnyAsync(
            u => u.SupplierOrgId == supplierOrgId || u.OrgId == supplierOrgId, cancellationToken);

    public async Task<SupplierInvitePreview> GetInviteAsync(string? inviteToken, CancellationToken cancellationToken = default)
    {
        if (!SupplierInviteTokens.TryNormalize(inviteToken, out var token))
            throw InviteInvalid();

        var tokenHash = SupplierInviteTokens.Hash(token);
        var invite = await db.SupplierInviteRecords.AsNoTracking()
            .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);
        EnsureInviteUsable(invite);

        return new SupplierInvitePreview(
            invite!.Email.Trim(),
            invite.ComuneCode.Trim(),
            await ResolveComuneNameAsync(invite.ComuneCode, cancellationToken),
            DeserializeStrings(invite.CategoriesJson),
            invite.ExpiresAt);
    }

    /// <summary>
    /// True when two values name the same comune: written alike, or both found in the official list as the same comune (an
    /// invite stores the ISTAT code while an older registration form may still send the cadastral code, SU-04).
    /// </summary>
    private async Task<bool> IsSameComuneAsync(string a, string b, CancellationToken cancellationToken)
    {
        a = a.Trim();
        b = b.Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        var resolved = await comuneDirectory.ResolveAsync([a, b], cancellationToken);
        return resolved.TryGetValue(a, out var first) && resolved.TryGetValue(b, out var second) && first.IstatCode == second.IstatCode;
    }

    private static DomainRuleException InviteInvalid() =>
        new("supplier_invite_invalid", "SupplierInviteInvalid");

    private static void EnsureInviteUsable(SupplierInviteRecord? invite)
    {
        if (invite is null)
            throw InviteInvalid();
        if (invite.IsUsed)
            throw new DomainRuleException("supplier_invite_used", "SupplierInviteUsed");
        if (invite.RevokedAt is not null)
            throw new DomainRuleException("supplier_invite_revoked", "SupplierInviteRevoked");
        if (invite.ExpiresAt <= DateTime.UtcNow)
            throw new DomainRuleException("supplier_invite_expired", "SupplierInviteExpired");
    }

    private static bool EmailsMatch(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a)
        && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static DomainConflictException SupplierEmailTaken() =>
        new("supplier_email_taken", "SupplierEmailTaken");

    private async Task<bool> IsSupplierEmailTakenAsync(string? email, CancellationToken cancellationToken)
    {
        var normalized = SupplierProfileEmailIndex.Normalize(email);
        if (normalized.Length == 0)
            return false;

        return await db.SupplierProfiles.AsNoTracking()
            .AnyAsync(sp => sp.Email.Trim().ToLower() == normalized, cancellationToken);
    }

    public async Task<SupplierProfile?> GetProfileAsync(Guid orgId, CancellationToken cancellationToken = default) =>
        await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);

    public async Task<SupplierProfile?> UpdateProfileAsync(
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
        bool? acceptsEurAndChfCleaning = null)
    {
        if (currency is not null && !StayCurrency.IsSupported(currency))
            throw new DomainRuleException(SupplierCurrency.InvalidCode, SupplierCurrency.InvalidMessageKey);

        var categoryCodes = categories is null ? null : ServiceCategories.RequireAll(categories);

        var istatCodes = comuneIstatCodes is null ? null : await RequireListedComuniAsync(comuneIstatCodes, cancellationToken);
        var regionCodes = coverageRegions is null ? null : RequireCoverageRegions(coverageRegions);
        var radiusAreas = coverageRadiusAreas is null ? null : await RequireRadiusAreasAsync(coverageRadiusAreas, cancellationToken);
        if ((regionCodes is { Count: > 0 } || radiusAreas is { Count: > 0 })
            && featureFlags?.IsEnabled(FeatureFlags.SupplierCoverageAreas) != true)
            throw new DomainRuleException(SupplierCoverageAreas.DisabledCode, SupplierCoverageAreas.DisabledMessageKey);

        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);
        if (profile is null)
            return null;

        var missingBefore = SupplierActivationRules.ProfileBlockers(profile).Select(b => b.Code).ToHashSet();

        if (acceptsEurAndChfCleaning.HasValue)
            profile.AcceptsEurAndChfCleaning = acceptsEurAndChfCleaning.Value;

        if (currency is not null && StayCurrency.Normalize(currency) != SupplierCurrency.Of(profile))
        {
            if (await HasWorkInProgressAsync(orgId, cancellationToken))
                throw new DomainRuleException(SupplierCurrency.LockedCode, SupplierCurrency.LockedMessageKey);

            profile.Currency = StayCurrency.Normalize(currency);
        }

        if (legalName is not null) profile.LegalName = legalName;
        if (vatNumber is not null) profile.VatNumber = vatNumber.Length == 0 ? null : vatNumber;
        if (phone is not null) profile.Phone = phone;
        if (categoryCodes is not null) profile.CategoriesJson = JsonSerializer.Serialize(categoryCodes, JsonOpts);
        if (comuni is not null) profile.ComuniJson = JsonSerializer.Serialize(comuni, JsonOpts);
        if (istatCodes is not null) profile.ComuneIstatCodesJson = JsonSerializer.Serialize(istatCodes, JsonOpts);
        if (regionCodes is not null) profile.RegionIstatCodesJson = SupplierCoverageAreas.WriteRegions(regionCodes);
        if (radiusAreas is not null) profile.RadiusAreasJson = SupplierCoverageAreas.WriteRadiusAreas(radiusAreas);
        if (bio is not null) profile.Bio = bio.Length == 0 ? null : bio;
        if (photoUrls is not null) profile.PhotoUrlsJson = JsonSerializer.Serialize(photoUrls, JsonOpts);
        profile.UpdatedAt = DateTime.UtcNow;

        // An active supplier is shown to hosts because it met the requirements (SU-05): an edit cannot take them away
        // (empty categories, comuni or description would leave an "Active" profile that no host can find).
        if (profile.Status == SupplierStatus.Active)
        {
            var removed = SupplierActivationRules.ProfileBlockers(profile).Select(b => b.Code).Where(c => !missingBefore.Contains(c)).ToList();
            if (removed.Count > 0)
            {
                db.Entry(profile).State = EntityState.Detached;
                throw new DomainRuleException(
                    SupplierActivation.ProfileRequirementsCode, SupplierActivation.ProfileRequirementsMessageKey);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return profile;
    }

    // The currency is the one of every amount of a request, a payment and an order: it changes only when none of them is still going.
    private async Task<bool> HasWorkInProgressAsync(Guid orgId, CancellationToken cancellationToken)
    {
        ServiceRequestStatus[] over = [ServiceRequestStatus.Pagato, ServiceRequestStatus.Rifiutato, ServiceRequestStatus.Annullato];
        if (await db.ServiceRequests.AnyAsync(r => r.SupplierOrgId == orgId && !over.Contains(r.Status), cancellationToken))
            return true;

        GuestSupplierOrderState[] settled = [GuestSupplierOrderState.Declined, GuestSupplierOrderState.Released, GuestSupplierOrderState.Resolved];
        return await db.GuestSupplierOrders.AnyAsync(o => o.SupplierOrgId == orgId && !settled.Contains(o.State), cancellationToken);
    }

    public async Task<SupplierActivationState?> GetActivationAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        var profile = await db.SupplierProfiles.AsNoTracking().FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);
        if (profile is null)
            return null;

        var currentTosVersion = legalDocuments.GetTos().Version;
        var tos = SupplierActivationRules.TosState(profile, currentTosVersion);
        var steps = SupplierActivationRules.Steps(profile, tos);

        var firstIncomplete = steps.FindIndex(s => s.Required && s.Status != SupplierActivation.StepStatus.Completed);
        var current = profile.ActivationStep is >= 1 and <= SupplierActivation.StepCount
            ? profile.ActivationStep.Value
            : (firstIncomplete >= 0 ? firstIncomplete + 1 : SupplierActivation.StepCount);

        return new SupplierActivationState(steps, current, tos);
    }

    public async Task SetActivationStepAsync(Guid orgId, int step, CancellationToken cancellationToken = default)
    {
        if (step is < 1 or > SupplierActivation.StepCount)
            throw new DomainRuleException(SupplierActivation.StepInvalidCode, SupplierActivation.StepInvalidMessageKey, SupplierActivation.StepCount);

        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken)
            ?? throw new KeyNotFoundException($"Supplier profile not found for org {orgId}");

        if (profile.ActivationStep == step)
            return;

        profile.ActivationStep = step;
        profile.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<SupplierProfile> CompleteActivationAsync(
        Guid orgId,
        bool tosAccepted,
        string? tosVersion,
        string userId,
        string? clientIpAddress,
        CancellationToken cancellationToken = default)
    {
        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken)
            ?? throw new KeyNotFoundException($"Supplier profile not found for org {orgId}");

        if (profile.Status == SupplierStatus.Suspended)
            throw new DomainRuleException("supplier_suspended", "SupplierSuspended");

        var blockers = SupplierActivationRules.ProfileBlockers(profile).Select(b => b.Code).ToList();
        if (!tosAccepted)
            blockers.Add(SupplierActivation.Blockers.TosNotAccepted);
        if (blockers.Count > 0)
        {
            logger.LogInformation("Supplier {OrgId} activation refused: {Blockers}", orgId, string.Join(',', blockers));
            throw new SupplierActivationBlockedException(blockers);
        }

        var accepted = RequireCurrentTosVersion(tosVersion);
        RecordTosAcceptance(profile, accepted, userId, clientIpAddress);
        profile.Status = SupplierStatus.Active;
        profile.ActivationStep = SupplierActivation.StepCount;

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Supplier {OrgId} activated (Terms {TosVersion})", orgId, accepted);

        try
        {
            await EnsureShowcaseSlugAsync(orgId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not generate the showcase slug of supplier {OrgId}", orgId);
        }

        return profile;
    }

    public async Task<string?> EnsureShowcaseSlugAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);
        if (profile is null)
            return null;
        if (!string.IsNullOrEmpty(profile.ShowcaseSlug))
            return profile.ShowcaseSlug;
        if (profile.Status != SupplierStatus.Active)
            return null;

        // The name, then the name with a number, then with a random suffix; the unique index decides under concurrency
        // (23505: another supplier took it between the check and the save), and the next candidate is tried.
        var baseSlug = SupplierShowcaseSlug.FromName(profile.LegalName);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = attempt == 0 ? baseSlug
                : attempt < 4 ? $"{baseSlug}-{attempt + 1}"
                : $"{baseSlug}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";

            if (await db.SupplierProfiles.AsNoTracking().AnyAsync(sp => sp.ShowcaseSlug == candidate, cancellationToken))
                continue;

            profile.ShowcaseSlug = candidate;
            profile.UpdatedAt = DateTime.UtcNow;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Supplier {OrgId} showcase slug {Slug}", orgId, candidate);
                return candidate;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                profile.ShowcaseSlug = null;
            }
        }

        throw new InvalidOperationException($"No free showcase slug found for supplier {orgId}.");
    }

    public async Task<SupplierProfile> AcceptTosAsync(
        Guid orgId,
        string? tosVersion,
        string userId,
        string? clientIpAddress,
        CancellationToken cancellationToken = default)
    {
        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken)
            ?? throw new KeyNotFoundException($"Supplier profile not found for org {orgId}");

        var accepted = RequireCurrentTosVersion(tosVersion);
        RecordTosAcceptance(profile, accepted, userId, clientIpAddress);

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Supplier {OrgId} accepted Terms {TosVersion}", orgId, accepted);
        return profile;
    }

    /// <summary>The version the supplier saw must be the one in force (like the host consents): 409 otherwise.</summary>
    private string RequireCurrentTosVersion(string? tosVersion)
    {
        var current = legalDocuments.GetTos().Version;
        if (!string.Equals(tosVersion, current, StringComparison.Ordinal))
        {
            throw new DomainConflictException(
                SupplierActivation.TosVersionStaleCode, SupplierActivation.TosVersionStaleMessageKey);
        }

        return current;
    }

    private void RecordTosAcceptance(SupplierProfile profile, string version, string userId, string? clientIpAddress)
    {
        var now = DateTime.UtcNow;
        profile.TosAcceptedAt = now;
        profile.TosVersion = version;
        profile.UpdatedAt = now;

        db.ConsentRecords.Add(new ConsentRecord
        {
            UserId = userId,
            OrgId = profile.OrgId,
            Type = ConsentType.Tos,
            Version = version,
            IpAddress = clientIpAddress,
            RecordedAt = now,
        });
    }

    public async Task<IReadOnlyList<(DateOnly Date, bool Available)>> GetAvailabilityAsync(
        Guid orgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        var rows = await db.SupplierAvailability
            .AsNoTracking()
            .Where(sa => sa.OrgId == orgId && sa.Date >= from && sa.Date <= to)
            .OrderBy(sa => sa.Date)
            .ToListAsync(cancellationToken);

        return rows.Select(sa => (sa.Date, sa.Available)).ToList();
    }

    public async Task<int> UpdateAvailabilityAsync(
        Guid orgId,
        IEnumerable<(DateOnly Date, bool Available)> entries,
        CancellationToken cancellationToken = default)
    {
        var entriesList = entries.ToList();
        var dates = entriesList.Select(e => e.Date).ToList();

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, CalendarSyncService.AvailabilityLock(orgId));

        var existing = await db.SupplierAvailability
            .Where(sa => sa.OrgId == orgId && dates.Contains(sa.Date))
            .ToListAsync(cancellationToken);

        int count = 0;
        foreach (var (date, available) in entriesList)
        {
            var record = existing.FirstOrDefault(e => e.Date == date);
            if (record is null)
            {
                db.SupplierAvailability.Add(new SupplierAvailability
                {
                    OrgId = orgId,
                    Date = date,
                    Available = available,
                    Source = SupplierAvailabilitySource.Manual,
                });
            }
            else if (record.Available != available)
            {
                record.Available = available;
                record.Source = SupplierAvailabilitySource.Manual;
            }

            count++;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return count;
    }

    public async Task<IReadOnlyList<SupplierProfile>> GetActiveByComuneAsync(
        ComuneTarget target,
        string? category,
        CancellationToken cancellationToken = default) =>
        (await GetActiveByComuniAsync([target], category, cancellationToken)).Suppliers;

    public async Task<PropertySupplierChoices> GetActiveForPropertyAsync(Guid hostOrgId, Guid propertyId,
        IReadOnlyCollection<ComuneTarget> targets, string? category, CancellationToken cancellationToken = default)
    {
        // Nothing is converted: unless the host may use suppliers of another currency, a property is offered only the suppliers that work in its currency,
        // or, for cleaning, those that accept both euro and Swiss franc properties.
        var suppliers = SupplierServiceCatalogService.SuppliersForProperty(db, hostOrgId, propertyId);
        if (featureFlags?.IsEnabled(FeatureFlags.CrossCurrencySuppliers) != true)
        {
            var propertyCurrency = db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .Where(p => p.Id == propertyId && p.OrgId == hostOrgId)
                .Select(p => p.Currency);
            suppliers = suppliers.Where(sp =>
                propertyCurrency.Contains(sp.Currency) ||
                (sp.AcceptsEurAndChfCleaning && (category == null || category == ServiceCategories.Cleaning)
                 && propertyCurrency.Any(c => c == StayCurrency.Euro || c == StayCurrency.SwissFranc)));
        }

        var visible = await ActiveCoveringAsync(suppliers, targets, category, cancellationToken);
        var ids = visible.Suppliers.Select(s => s.OrgId).ToArray();
        var hostOrigin = await SupplierServiceCatalogService.HostOriginSupplierIds(db, hostOrgId)
            .Where(id => ids.Contains(id)).ToHashSetAsync(cancellationToken);
        return visible with { HostOriginIds = hostOrigin };
    }

    public async Task<PropertySupplierChoices> GetActiveForOrgAsync(Guid hostOrgId,
        IReadOnlyCollection<ComuneTarget> targets, string? category, CancellationToken cancellationToken = default)
    {
        var currency = await OrgRequestCurrency.OfAsync(db, hostOrgId, cancellationToken);
        var visible = await ActiveCoveringAsync(
            SupplierServiceCatalogService.SuppliersForOrg(db, hostOrgId).Where(sp => sp.Currency == currency),
            targets, category, cancellationToken);
        var ids = visible.Suppliers.Select(s => s.OrgId).ToArray();
        var hostOrigin = await SupplierServiceCatalogService.HostOriginSupplierIds(db, hostOrgId)
            .Where(id => ids.Contains(id)).ToHashSetAsync(cancellationToken);
        return visible with { HostOriginIds = hostOrigin };
    }

    public Task<PropertySupplierChoices> GetActiveByComuniAsync(
        IReadOnlyCollection<ComuneTarget> targets,
        string? category,
        CancellationToken cancellationToken = default)
    {
        var publicIds = SupplierServiceCatalogService.PublicSupplierIds(db);
        return ActiveCoveringAsync(db.SupplierProfiles.Where(sp => sp.GuestPortalMarketplaceEnabled || publicIds.Contains(sp.OrgId)), targets, category, cancellationToken);
    }

    public async Task<PropertySupplierChoices> GetActiveForOrgComuniAsync(
        Guid hostOrgId,
        string? category,
        CancellationToken cancellationToken = default)
    {
        var locations = await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == hostOrgId && p.RentalMode == RentalMode.Short)
            .Select(p => new { p.ComuneIstatCode, p.City, p.Latitude, p.Longitude, p.RegionCode, p.Country })
            .Distinct()
            .ToListAsync(cancellationToken);
        var targets = locations
            .Select(p => ComuneTarget.ForLocation(p.ComuneIstatCode, p.City, p.Latitude, p.Longitude, p.RegionCode, p.Country))
            .ToList();
        return await GetActiveByComuniAsync(targets, category, cancellationToken);
    }

    private async Task<PropertySupplierChoices> ActiveCoveringAsync(IQueryable<SupplierProfile> profiles,
        IReadOnlyCollection<ComuneTarget> targets, string? category, CancellationToken cancellationToken)
    {
        var categoryCode = string.IsNullOrWhiteSpace(category) ? null : ServiceCategories.Require(category);
        if (targets.Count == 0)
            return new PropertySupplierChoices([], null, new Dictionary<Guid, double>());

        var active = await profiles.AsNoTracking()
            .Where(sp => sp.Status == SupplierStatus.Active)
            .ToListAsync(cancellationToken);
        var candidates = categoryCode is null ? active
            : active.Where(sp => DeserializeStrings(sp.CategoriesJson).Contains(categoryCode, StringComparer.Ordinal)).ToList();
        var distances = await comuneMatcher.MatchingDistancesAsync(candidates, targets, cancellationToken);
        return new PropertySupplierChoices(candidates.Where(sp => distances.ContainsKey(sp.OrgId)).ToList(), null, distances);
    }

    public async Task<IReadOnlyList<UnmappedServiceCategory>> GetUnmappedCategoriesAsync(CancellationToken cancellationToken = default)
    {
        var unmapped = new List<UnmappedServiceCategory>();

        var profiles = await db.SupplierProfiles
            .AsNoTracking()
            .OrderBy(sp => sp.OrgId)
            .Select(sp => new { sp.OrgId, sp.CategoriesJson })
            .ToListAsync(cancellationToken);
        foreach (var profile in profiles)
        {
            unmapped.AddRange(DeserializeStrings(profile.CategoriesJson)
                .Where(value => !ServiceCategories.IsKnown(value))
                .Select(value => new UnmappedServiceCategory("supplier_profile", profile.OrgId, value)));
        }

        var invites = await db.SupplierInviteRecords
            .AsNoTracking()
            .Where(i => i.CategoriesJson != null)
            .OrderBy(i => i.Id)
            .Select(i => new { i.Id, i.CategoriesJson })
            .ToListAsync(cancellationToken);
        foreach (var invite in invites)
        {
            unmapped.AddRange(DeserializeStrings(invite.CategoriesJson)
                .Where(value => !ServiceCategories.IsKnown(value))
                .Select(value => new UnmappedServiceCategory("supplier_invite", invite.Id, value)));
        }

        var known = ServiceCategories.All.ToList();
        var requests = await db.ServiceRequests
            .AsNoTracking()
            .Where(sr => !known.Contains(sr.Category))
            .OrderBy(sr => sr.CreatedAt)
            .Select(sr => new { sr.Id, sr.Category })
            .ToListAsync(cancellationToken);
        unmapped.AddRange(requests.Select(sr => new UnmappedServiceCategory("service_request", sr.Id, sr.Category)));

        return unmapped;
    }

    private static IReadOnlyList<string> DeserializeStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            return document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<SupplierInvite> CreateInviteAsync(
        string email,
        string comuneCode,
        IEnumerable<string>? categories,
        string? message,
        CancellationToken cancellationToken = default)
    {
        var categoryCodes = categories is null ? null : ServiceCategories.RequireAll(categories);

        email = email.Trim();
        comuneCode = comuneCode.Trim();

        // With the official list imported the invite names a comune of it, stored by its ISTAT code (SU-04); a cadastral code
        // or a name that identifies one is turned into it. Without the list the value is kept as written.
        var comune = await ResolveInviteComuneAsync(comuneCode, cancellationToken);
        if (comune is not null)
            comuneCode = comune.IstatCode;

        var existing = await db.SupplierInviteRecords
            .FirstOrDefaultAsync(
                i => i.Email == email && i.InvitedByOrgId == null && i.TokenHash != null && !i.IsUsed && i.RevokedAt == null
                    && i.ExpiresAt > DateTime.UtcNow,
                cancellationToken);

        if (existing is not null)
            throw new DomainConflictException(
                SupplierAdminErrorCodes.DuplicateInvite, SupplierAdminErrorCodes.DuplicateInviteMessageKey);

        if (await IsSupplierEmailTakenAsync(email, cancellationToken))
            throw SupplierEmailTaken();

        var invite = new SupplierInviteRecord
        {
            Email = email,
            ComuneCode = comuneCode,
            CategoriesJson = categoryCodes is not null
                ? JsonSerializer.Serialize(categoryCodes, JsonOpts)
                : null,
            Message = message,
        };
        return await IssueInviteAsync(
            invite, comune?.Name ?? await ResolveComuneNameAsync(comuneCode, cancellationToken), cancellationToken);
    }

    public async Task<SupplierInvite> CreateTrustedSupplierInviteAsync(
        Guid hostOrgId,
        string email,
        IReadOnlyCollection<Guid> propertyIds,
        CancellationToken cancellationToken = default,
        SupplierInviteIdentity? identity = null)
    {
        email = email.Trim();
        var assigned = propertyIds.Distinct().ToList();
        await using var transaction = await LockHostInviteAsync(hostOrgId, email, cancellationToken);

        var duplicate = await db.SupplierInviteRecords.AnyAsync(
            i => i.Email.ToLower() == email.ToLower() && i.InvitedByOrgId == hostOrgId && (i.TokenHash != null || i.IdentityReviewJson != null) && !i.IsUsed && i.RevokedAt == null
                && i.ExpiresAt > DateTime.UtcNow,
            cancellationToken);
        if (duplicate)
            throw new DomainConflictException(
                SupplierAdminErrorCodes.DuplicateInvite, SupplierAdminErrorCodes.DuplicateInviteMessageKey);

        var (comuneCode, comuneName) = await ResolveHostInviteComuneAsync(hostOrgId, assigned, cancellationToken);
        var supplied = NormalizeIdentity(identity);
        var matches = await FindIdentityMatchesAsync(email, supplied, cancellationToken);
        var known = matches.SingleOrDefault(x => x.EmailMatch);
        var invite = new SupplierInviteRecord
        {
            Email = email,
            ComuneCode = comuneCode,
            InvitedByOrgId = hostOrgId,
            HostOriginAtInvitation = known?.Published != true,
            IdentifiedSupplierOrgId = known?.Id,
            AssignedPropertyIds = assigned.Count == 0 ? null : assigned,
        };
        if (matches.Any(x => !x.EmailMatch) || known != null &&
            ((supplied.VatNumber != null && known.HasVat && !known.VatMatch) ||
             (supplied.FiscalCode != null && known.HasFiscal && !known.FiscalMatch) ||
             (supplied.Phone != null && known.HasPhone && !known.PhoneMatch)))
        {
            invite.IdentityReviewJson = JsonSerializer.Serialize(new ReviewEvidence(supplied, matches), JsonOpts);
            invite.ExpiresAt = DateTime.UtcNow.Add(SupplierInviteTokens.Validity);
            db.SupplierInviteRecords.Add(invite);
            await db.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            return new SupplierInvite(invite.Id, invite.ExpiresAt);
        }
        return await IssueInviteAsync(invite, comuneName, cancellationToken, transaction);
    }

    private async Task<SupplierInvite> IssueInviteAsync(
        SupplierInviteRecord invite,
        string? comuneName,
        CancellationToken cancellationToken,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null)
    {
        var token = SupplierInviteTokens.Generate();
        invite.TokenHash = SupplierInviteTokens.Hash(token);
        invite.ExpiresAt = DateTime.UtcNow.Add(SupplierInviteTokens.Validity);

        var inviteEmail = BuildInviteEmail(invite, token, comuneName);

        if (db.Entry(invite).State == EntityState.Detached)
            db.SupplierInviteRecords.Add(invite);
        await db.SaveChangesAsync(cancellationToken);

        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        if (!emailQueue.Enqueue(invite.Email, inviteEmail, EmailTemplates.Names.SupplierInvite))
            logger.LogWarning("Supplier invite {InviteId} created but its email was not queued", invite.Id);

        logger.LogInformation(
            "Supplier invite {InviteId} created for {MaskedEmail} by {Inviter}, expires {ExpiresAt}",
            invite.Id,
            LogRedaction.MaskEmail(invite.Email),
            invite.InvitedByOrgId is Guid hostOrgId ? $"org {hostOrgId}" : "an admin",
            invite.ExpiresAt);
        return new SupplierInvite(invite.Id, invite.ExpiresAt);
    }

    /// <summary>
    /// The comune of a host's invite (#977), from its properties, the assigned ones first and then the oldest: the first ISTAT
    /// code they store, else the first city the official list knows, else the first city as written (a place outside the
    /// list, abroad for instance), as an invite created before the list kept it. 422
    /// <c>trusted_supplier_invite_comune_missing</c> when no property names a place.
    /// </summary>
    private async Task<(string Code, string? Name)> ResolveHostInviteComuneAsync(
        Guid hostOrgId,
        IReadOnlyCollection<Guid> assigned,
        CancellationToken cancellationToken)
    {
        var properties = (await db.Properties.AsNoTracking()
                .Where(p => p.OrgId == hostOrgId)
                .OrderBy(p => p.CreatedAt)
                .Select(p => new { p.Id, p.ComuneIstatCode, p.City })
                .ToListAsync(cancellationToken))
            .OrderBy(p => assigned.Contains(p.Id) ? 0 : 1)
            .ToList();

        var istatCode = properties
            .Select(p => p.ComuneIstatCode?.Trim())
            .FirstOrDefault(code => !string.IsNullOrEmpty(code));
        if (istatCode is not null)
            return (istatCode, (await comuneDirectory.FindByIstatCodeAsync(istatCode, activeOnly: false, cancellationToken))?.Name);

        var cities = properties
            .Select(p => p.City?.Trim() ?? string.Empty)
            .Where(city => city.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (cities.Count > 0 && await comuneDirectory.IsAvailableAsync(cancellationToken))
        {
            var listed = await comuneDirectory.ResolveAsync(cities, cancellationToken);
            foreach (var city in cities)
            {
                if (listed.TryGetValue(city, out var comune) && comune.IsActive)
                    return (comune.IstatCode, comune.Name);
            }
        }

        var asWritten = cities.FirstOrDefault(city => city.Length <= HostInviteComuneMaxLength);
        return asWritten is not null
            ? (asWritten, null)
            : throw new DomainRuleException("trusted_supplier_invite_comune_missing", "TrustedSupplierInviteComuneMissing");
    }

    private const int HostInviteComuneMaxLength = 20;

    public async Task<Guid?> GetOrProvisionSupplierOrgIdAsync(
        string userId,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken = default)
    {
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
            return await GetOrProvisionSupplierOrgIdCoreAsync(userId, email, firstName, lastName, cancellationToken);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            try
            {
                var orgId = await GetOrProvisionSupplierOrgIdCoreAsync(userId, email, firstName, lastName, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return orgId;
            }
            catch (DbUpdateException ex) when (SupplierProfileEmailIndex.IsViolation(ex))
            {
                throw SupplierEmailTaken();
            }
            catch (Exception ex) when (attempt == 1 && IsProvisioningSerializationRace(ex))
            {
                logger.LogWarning(
                    ex,
                    "Retrying supplier org provisioning after serialization conflict for user {UserId}",
                    userId);
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
            }
        }

        return null;
    }

    private async Task<Guid?> GetOrProvisionSupplierOrgIdCoreAsync(
        string userId,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
            return null;

        var resolvedEmail = string.IsNullOrWhiteSpace(email) ? user.Email : email;

        if (user.SupplierOrgId is Guid supplierOrgId)
        {
            var supplierOrg = await db.Orgs.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == supplierOrgId, cancellationToken);
            if (supplierOrg?.OrgType == OrgType.Supplier)
            {
                var supplierProfile = await db.SupplierProfiles.AsNoTracking()
                    .FirstOrDefaultAsync(sp => sp.OrgId == supplierOrgId, cancellationToken);
                if (supplierProfile is not null)
                    return supplierOrgId;
            }
        }

        if (user.OrgId is Guid linkedOrgId)
        {
            var linkedOrg = await db.Orgs.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == linkedOrgId, cancellationToken);
            if (linkedOrg?.OrgType == OrgType.Supplier)
            {
                var linkedProfile = await db.SupplierProfiles.AsNoTracking()
                    .FirstOrDefaultAsync(sp => sp.OrgId == linkedOrgId, cancellationToken);
                if (linkedProfile is not null)
                {
                    if (user.SupplierOrgId != linkedOrgId)
                    {
                        user.SupplierOrgId = linkedOrgId;
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    return linkedOrgId;
                }
            }
        }

        // No email lookup (A4-23, A1-13): the email of the token is not proof of owning a profile registered with it,
        // and an unverified Auth0 account could take over that supplier. An existing profile is joined only through
        // its invite (RegisterAsync) or an explicit claim (ClaimAsync: claim token, or verified email).

        // Step 2: Auto-provisioning — last resort (a Supplier role given by hand, without any profile).
        // Never a second profile for an email that already has one (SU-14, A4-22: that is how the duplicates were
        // born): the account links the existing profile with the claim (token or verified email, SU-02) instead.
        if (await IsSupplierEmailTakenAsync(resolvedEmail, cancellationToken))
        {
            logger.LogWarning(
                "Supplier org not provisioned for user {UserId}: a supplier profile already has the email {MaskedEmail}",
                userId, LogRedaction.MaskEmail(resolvedEmail));
            throw SupplierEmailTaken();
        }

        logger.LogWarning(
            "Auto-provisioning supplier org for user {UserId} (email={MaskedEmail})",
            userId, LogRedaction.MaskEmail(resolvedEmail));

        var displayName = $"{firstName} {lastName}".Trim();
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = string.IsNullOrWhiteSpace(resolvedEmail) ? "Fornitore" : resolvedEmail;

        var slug = $"supplier-{Guid.NewGuid():N}"[..30];
        var org = new Org
        {
            Name = displayName,
            Slug = slug,
            DisplayName = displayName,
            ContactEmail = resolvedEmail,
            OrgType = OrgType.Supplier,
            PlanTier = PlanTier.Starter,
        };
        db.Orgs.Add(org);

        var profile = new SupplierProfile
        {
            OrgId = org.Id,
            Email = resolvedEmail.Trim(),
            LegalName = displayName,
            Phone = string.Empty,
        };
        db.SupplierProfiles.Add(profile);

        user.SupplierOrgId = org.Id;
        user.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Auto-provisioned supplier org {OrgId} for user {UserId}", org.Id, userId);
        return org.Id;
    }

    private async Task<(Org Org, SupplierProfile Profile)?> TryGetExistingSupplierRegistrationAsync(
        User user,
        CancellationToken cancellationToken)
    {
        var candidateOrgIds = new[] { user.SupplierOrgId, user.OrgId }
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        foreach (var orgId in candidateOrgIds)
        {
            var org = await db.Orgs.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, cancellationToken);
            if (org is null)
                continue;

            var profile = await db.SupplierProfiles.AsNoTracking()
                .FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);
            if (profile is null)
                continue;

            if (user.SupplierOrgId != orgId)
            {
                user.SupplierOrgId = orgId;
                user.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }

            return (org, profile);
        }

        return null;
    }

    private static bool IsProvisioningSerializationRace(Exception ex) =>
        ex is PostgresException { SqlState: "40001" or "40P01" } ||
        ex.InnerException is not null && IsProvisioningSerializationRace(ex.InnerException);

    public async Task<SupplierDashboard> GetDashboardStatsAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        var profile = await db.SupplierProfiles.AsNoTracking()
            .FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);

        if (profile is null)
            return new SupplierDashboard(0, "Unknown", 0, "None", null, null, null, nameof(SupplierCalendarSyncStatus.None), DateTime.UtcNow);

        var today = TimeProvider.System.TodayInRomeAsDateOnly();

        var categories = JsonSerializer.Deserialize<string[]>(profile.CategoriesJson, JsonOpts) ?? [];
        var hasZone = SupplierActivationRules.HasComuni(profile);
        var hasBio = !string.IsNullOrWhiteSpace(profile.Bio);
        var hasTos = profile.TosAcceptedAt.HasValue;
        int completionSteps = 1 + (categories.Length > 0 ? 1 : 0) + (hasZone ? 1 : 0) + (hasBio ? 1 : 0) + (hasTos ? 1 : 0);
        int profileCompletionPercent = (int)Math.Round(completionSteps / 5.0 * 100);

        var thirtyDaysFromNow = today.AddDays(29);
        var availRows = await db.SupplierAvailability.AsNoTracking()
            .Where(sa => sa.OrgId == orgId && sa.Date >= today && sa.Date <= thirtyDaysFromNow)
            .ToListAsync(cancellationToken);

        double availabilityRate = 0;
        if (availRows.Count > 0)
        {
            int availableDays = availRows.Count(sa => sa.Available);
            availabilityRate = Math.Round((double)availableDays / availRows.Count, 2);
        }

        return new SupplierDashboard(
            profileCompletionPercent,
            profile.Status.ToString(),
            availabilityRate,
            profile.CalendarSyncType.ToString(),
            profile.IcalFeedUrl,
            profile.CalendarLastSyncAt,
            profile.CalendarSyncError,
            profile.CalendarSyncStatus.ToString(),
            profile.UpdatedAt,
            profile.IcalExportTokenHash is not null,
            profile.IcalExportReadAt);
    }

    public async Task<SupplierProfile?> UpdateCalendarSyncAsync(
        Guid orgId,
        CalendarSyncType syncType,
        string? icalFeedUrl,
        string? calendarSyncError,
        CancellationToken cancellationToken = default)
    {
        if (icalFeedUrl is not null && !externalHttpClient.TryValidateUrl(icalFeedUrl, out _))
        {
            throw new DomainRuleException(
                ICalErrorCodes.InvalidUrl,
                ICalErrorCodes.MessageKey(ICalErrorCodes.InvalidUrl));
        }

        var profile = await db.SupplierProfiles.FirstOrDefaultAsync(sp => sp.OrgId == orgId, cancellationToken);
        if (profile is null)
            return null;

        var newUrl = icalFeedUrl?.Trim();
        var feedChanged = profile.CalendarSyncType != syncType
            || !string.Equals(profile.IcalFeedUrl, newUrl, StringComparison.Ordinal);
        if (feedChanged)
        {
            var staleEvents = await db.SupplierFreeCalendarEvents
                .Where(e => e.OrgId == orgId)
                .ToListAsync(cancellationToken);
            db.SupplierFreeCalendarEvents.RemoveRange(staleEvents);
        }

        profile.CalendarSyncType = syncType;
        profile.IcalFeedUrl = newUrl;
        profile.CalendarSyncError = calendarSyncError;
        profile.CalendarSyncStatus = syncType == CalendarSyncType.ICalFeed && !string.IsNullOrWhiteSpace(profile.IcalFeedUrl)
            ? SupplierCalendarSyncStatus.Syncing
            : SupplierCalendarSyncStatus.None;
        profile.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        return profile;
    }

    private EmailContent BuildInviteEmail(SupplierInviteRecord invite, string token, string? comuneName) =>
        SupplierInviteEmails.Build(publicSiteLinks, invite, token, comuneName);

    private Task<string?> ResolveComuneNameAsync(string comuneCode, CancellationToken cancellationToken) =>
        SupplierInviteEmails.ResolveComuneNameAsync(pilotComuni, comuneDirectory, comuneCode, cancellationToken);

    /// <summary>
    /// The comune an invite is for, when the official list is imported: it must be one of its active comuni (an ISTAT code,
    /// a cadastral code or a unique name), else 422 <c>comune_istat_unknown</c>. <c>null</c> when the list is not imported.
    /// </summary>
    private async Task<Comune?> ResolveInviteComuneAsync(string comuneCode, CancellationToken cancellationToken)
    {
        if (!await comuneDirectory.IsAvailableAsync(cancellationToken))
            return null;

        var resolved = await comuneDirectory.ResolveAsync([comuneCode], cancellationToken);
        if (resolved.TryGetValue(comuneCode, out var comune) && comune.IsActive)
            return comune;

        throw new DomainRuleException(ComuneErrorCodes.IstatUnknown, ComuneErrorCodes.IstatUnknownMessageKey, comuneCode);
    }

    private static IReadOnlyList<string> RequireCoverageRegions(IEnumerable<string> values)
    {
        var codes = new List<string>();
        foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            var region = SupplierCoverageAreas.FindRegion(value)
                ?? throw new DomainRuleException(SupplierCoverageAreas.RegionUnknownCode, SupplierCoverageAreas.RegionUnknownMessageKey, value.Trim());
            if (!codes.Contains(region.IstatCode, StringComparer.Ordinal))
                codes.Add(region.IstatCode);
        }

        return codes;
    }

    private async Task<IReadOnlyList<SupplierRadiusArea>> RequireRadiusAreasAsync(
        IReadOnlyCollection<SupplierRadiusArea> areas,
        CancellationToken cancellationToken)
    {
        if (areas.Count > SupplierCoverageAreas.MaxRadiusAreas)
            throw new DomainRuleException(
                SupplierCoverageAreas.TooManyRadiusAreasCode, SupplierCoverageAreas.TooManyRadiusAreasMessageKey, SupplierCoverageAreas.MaxRadiusAreas);

        if (areas.Any(area => !SupplierCoverageAreas.IsValidRadius(area.RadiusKm)))
            throw new DomainRuleException(
                SupplierCoverageAreas.RadiusInvalidCode, SupplierCoverageAreas.RadiusInvalidMessageKey,
                SupplierCoverageAreas.MinRadiusKm, SupplierCoverageAreas.MaxRadiusKm);

        if (areas.FirstOrDefault(area => !ComuneRules.IsIstatCode(area.ComuneIstatCode?.Trim())) is { } malformed)
            throw new DomainRuleException(ComuneErrorCodes.IstatUnknown, ComuneErrorCodes.IstatUnknownMessageKey, malformed.ComuneIstatCode ?? string.Empty);

        await RequireListedComuniAsync(areas.Select(area => area.ComuneIstatCode), cancellationToken);

        // One radius per comune: the widest wins, so sending the same centre twice never narrows what the supplier covers.
        return areas
            .GroupBy(area => area.ComuneIstatCode.Trim(), StringComparer.Ordinal)
            .Select(group => new SupplierRadiusArea(group.Key, group.Max(area => area.RadiusKm)))
            .ToList();
    }

    /// <summary>
    /// The ISTAT codes of <paramref name="codes"/>, trimmed and without repetitions, each one an active comune of the official
    /// list: 422 <c>comuni_dataset_unavailable</c> when the list is not imported, <c>comune_istat_unknown</c> for a code that
    /// is not in it, <c>comuni_too_many</c> above <see cref="ComuneErrorCodes.MaxSupplierComuni"/>.
    /// </summary>
    private async Task<IReadOnlyList<string>> RequireListedComuniAsync(IEnumerable<string> codes, CancellationToken cancellationToken)
    {
        var distinct = codes
            .Select(c => c?.Trim() ?? string.Empty)
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinct.Count == 0)
            return distinct;

        if (distinct.Count > ComuneErrorCodes.MaxSupplierComuni)
            throw new DomainRuleException(ComuneErrorCodes.TooMany, ComuneErrorCodes.TooManyMessageKey, ComuneErrorCodes.MaxSupplierComuni);

        if (!await comuneDirectory.IsAvailableAsync(cancellationToken))
            throw new DomainRuleException(ComuneErrorCodes.DatasetUnavailable, ComuneErrorCodes.DatasetUnavailableMessageKey);

        var found = await comuneDirectory.GetByIstatCodesAsync(distinct, cancellationToken);
        foreach (var code in distinct)
        {
            if (!found.TryGetValue(code, out var comune) || !comune.IsActive)
                throw new DomainRuleException(ComuneErrorCodes.IstatUnknown, ComuneErrorCodes.IstatUnknownMessageKey, code);
        }

        return distinct;
    }
}
