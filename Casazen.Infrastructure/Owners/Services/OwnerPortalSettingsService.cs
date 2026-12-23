using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.OrgTeam;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Owners.Services;

public sealed class OwnerPortalSettingsService(AppDbContext db, TimeProvider timeProvider, IActivityLog activityLog) : IOwnerPortalSettingsService
{
    public async Task<OwnerPortalSettings> GetAsync(Guid orgId, CancellationToken ct = default) =>
        await db.OrgOwnerPortalSettings.AsNoTracking().FirstOrDefaultAsync(s => s.OrgId == orgId, ct) is { } stored
            ? OwnerPortalVisibility.View(stored)
            : OwnerPortalSettings.Default;

    public async Task<OwnerPortalSettings> SaveAsync(Guid orgId, OwnerPortalSettings settings, string? actorUserId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var language = settings.DefaultLanguage?.Trim().ToLowerInvariant();
        if (language is not ("it" or "en"))
            throw new DomainRuleException(OwnerPortalSettingsErrors.LanguageInvalid, "OwnerPortalLanguageInvalid");

        // Two first saves made together would both insert the row of the agency.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OwnerPortalSettings, orgId.ToString("N")));
        var stored = await db.OrgOwnerPortalSettings.FirstOrDefaultAsync(s => s.OrgId == orgId, ct);
        if (stored is null)
        {
            stored = new OrgOwnerPortalSettings { OrgId = orgId };
            db.OrgOwnerPortalSettings.Add(stored);
        }

        stored.ShowBookings = settings.ShowBookings;
        stored.ShowStatements = settings.ShowStatements;
        stored.ShowDocuments = settings.ShowDocuments;
        stored.AllowMessages = settings.AllowMessages;
        stored.DefaultLanguage = language;
        stored.UpdatedAt = UtcDateTime.TruncateToMicroseconds(timeProvider.GetUtcNow().UtcDateTime);
        stored.UpdatedByUserId = actorUserId;
        activityLog.Record(OrgActivity.Of(orgId, OrgActivityType.OrgSettingsChanged, actorUserId, orgId.ToString()));
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return OwnerPortalVisibility.View(stored);
    }
}
