using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Owners.Services;

// One statement per agency and owner profile the caller reaches, each read in a scope of its own as that org (ADR-011), only for the granted properties
// and with the owner's view: no guest data, no reason of a correction, own stays only where the stays list would show them.
public sealed class OwnerPortalMonthlyStatementService(IServiceScopeFactory scopes) : IOwnerPortalMonthlyStatementService
{
    public async Task<OwnerPortalMonthlyStatements> GetAsync(OwnerPortalAccess access, int year, int month, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        access = access.ForStatements();
        access.Require(OwnerPortalPermission.AccountingRead);

        var statements = new List<OwnerPortalMonthlyStatement>();
        foreach (var reach in OwnerPortalReach.Of(access, null))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(reach.OrgId);
            var service = scope.ServiceProvider.GetRequiredService<IOwnerMonthlyStatementService>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var statement = await service.GetStatementAsync(reach.OrgId, reach.OwnerId, year, month, OwnerStatementAudience.Owner,
                new OwnerStatementView(reach.PropertyIds, reach.StayPropertyIds), ct);
            var agency = await db.Orgs.AsNoTracking().Where(o => o.Id == reach.OrgId).Select(o => o.Name).FirstOrDefaultAsync(ct) ?? string.Empty;
            statements.Add(new OwnerPortalMonthlyStatement(reach.OrgId, agency, statement));
        }

        return new OwnerPortalMonthlyStatements(
            year,
            month,
            statements.OrderBy(s => s.AgencyName, StringComparer.CurrentCulture).ThenBy(s => s.AgencyId).ThenBy(s => s.Statement.OwnerId).ToList());
    }
}
