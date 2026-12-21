using Casazen.Core.Features;
using Casazen.Infrastructure.Billing.Jobs;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void RegisterPlatformJobs(IRecurringJobManager recurringJobManager, IFeatureFlags featureFlags)
    {
        if (featureFlags.IsEnabled(FeatureFlags.CrmMarketing))
            recurringJobManager.AddOrUpdate<MarketingStudioJob>("marketing-studio", job => job.DispatchAsync(CancellationToken.None),
                Cron.Hourly(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        else
            recurringJobManager.RemoveIfExists("marketing-studio");

        if (featureFlags.IsEnabled(FeatureFlags.MarketingSocialPublishing))
            recurringJobManager.AddOrUpdate<SocialConnectionCheckJob>("social-connection-check", job => job.RunAsync(CancellationToken.None),
                "25 4 * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        else
            recurringJobManager.RemoveIfExists("social-connection-check");

        recurringJobManager.AddOrUpdate<StaffOutreachJob>(
            "staff-crm-dispatch", job => job.ExecuteAsync(CancellationToken.None),
            "* * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        recurringJobManager.AddOrUpdate<AgencyUsageJob>(
            "agency-monthly-unit-usage", job => job.ExecuteAsync(CancellationToken.None),
            "*/5 * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        if (featureFlags.IsEnabled(FeatureFlags.CurrentOfferOnly))
            recurringJobManager.AddOrUpdate<CurrentOfferMigrationJob>("current-offer-migration", job => job.ExecuteAsync(CancellationToken.None),
                "*/15 * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        else
            recurringJobManager.RemoveIfExists("current-offer-migration");

        recurringJobManager.AddOrUpdate<CommercialUsageJob>(
            "commercial-addon-usage", job => job.ExecuteAsync(CancellationToken.None),
            "40 2 * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        recurringJobManager.AddOrUpdate<PropertyActivationAccounts>(
            "expire-activation-credentials", accounts => accounts.PurgeExpiredAsync(CancellationToken.None),
            "10 3 * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
