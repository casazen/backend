using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.BackgroundJobs;

namespace Casazen.Web.Extensions;

/// <summary>
/// The end of a long-term lease in force (LR-14): the service that records a notice of non-renewal or an early termination and renews a lease
/// by itself, and the hourly job that does the renewal, and the daily job that reminds the landlord of the last day to give notice
/// (LR-11c-a). The endpoints and the jobs are always on, there is no flag. Context:
/// <c>docs/documentazione-tecnica.md#11-affitti-lunghi-e-inquilini</c>.
/// </summary>
public static class LongRentLeaseTermExtensions
{
    public static IServiceCollection AddCasazenLongRentLeaseTerm(this IServiceCollection services)
    {
        services.AddScoped<ILeaseTermService, LeaseTermService>();
        services.AddScoped<LeaseTermRenewalJob>();
        services.AddScoped<LeaseNoticeReminderJob>();
        return services;
    }
}
