using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.HostedServices;

/// <summary>
/// Seeds, at the start, the Italian short-let withholding rule of the configuration (<c>OwnerAccounting:ItalianShortLetRule</c>, ⚖ I9 and R5) as a rule set of every
/// agency that has owners and a property in Italy, <b>not approved</b>: the agency finds the draft among its rule sets and its accountant approves it (pinning the source)
/// or writes another; until then the payouts of its Italian owners decide nothing (the rule in force must be approved). Once per org and version
/// (<see cref="IOwnerFiscalProfileService.EnsureItalianShortLetDraftAsync"/>): an agency that gets its first owners is seeded at the next start. A failure is logged and
/// never stops the API. Logs carry counts and ids, nothing else.
/// </summary>
public class OwnerWithholdingDraftSeedHostedService(
    IServiceProvider serviceProvider,
    ILogger<OwnerWithholdingDraftSeedHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var fiscal = scope.ServiceProvider.GetRequiredService<IOwnerFiscalProfileService>();

            // The rule is the Italian withholding: an agency whose properties are all outside Italy (Ticino) never needs the draft.
            var withItalianProperties = await db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(p => p.Country == null || p.Country.Trim() == "" || p.Country.Trim().ToUpper() == "IT")
                .Select(p => p.OrgId)
                .Distinct()
                .ToListAsync(cancellationToken);
            var orgs = await db.PropertyOwners.IgnoreQueryFilters().AsNoTracking()
                .Select(o => o.OrgId)
                .Distinct()
                .Where(orgId => withItalianProperties.Contains(orgId))
                .ToListAsync(cancellationToken);
            var seeded = 0;
            foreach (var orgId in orgs)
            {
                if (await fiscal.EnsureItalianShortLetDraftAsync(orgId, cancellationToken) is not null)
                    seeded++;
            }

            logger.LogInformation("Italian short-let withholding draft on startup: {Seeded} seeded of {Orgs} agencies with owners", seeded, orgs.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Italian short-let withholding draft on startup failed: the rule sets of the agencies are unchanged (docs/documentazione-tecnica.md#10-agency-e-proprietari)");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
