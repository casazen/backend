using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Web.BackgroundJobs;

public class GuestGuideTranslationJob(
    AppDbContext db,
    GuestHouseGuideStorage guides,
    GuestGuideTranslator translator,
    IBackgroundTenantScope tenantScope,
    ILogger<GuestGuideTranslationJob> logger)
{
    [AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution("GuestGuideTranslationJob.ExecuteAsync:{1}", JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(Guid orgId, Guid propertyId, CancellationToken cancellationToken)
    {
        tenantScope.EnterOrg(orgId);
        var stored = await db.Properties.AsNoTracking()
            .Where(p => p.Id == propertyId && p.OrgId == orgId)
            .Select(p => p.GuestHouseGuideJson)
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null)
            return;

        var guide = guides.Read(propertyId, stored);
        var run = await translator.TranslateAsync(orgId, guide, cancellationToken);
        if (run.Translations is not null)
        {
            var json = guides.Protect(propertyId, guide with { Translations = run.Translations });
            var written = await db.Properties
                .Where(p => p.Id == propertyId && p.OrgId == orgId && p.GuestHouseGuideJson == stored)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.GuestHouseGuideJson, json), cancellationToken);
            if (written == 0)
                logger.LogInformation("Guide of property {PropertyId} saved again during its translation: the newer save translates it", propertyId);
        }

        if (!run.Complete)
            throw new InvalidOperationException($"The translation of the guide of property {propertyId} is incomplete");
    }
}
