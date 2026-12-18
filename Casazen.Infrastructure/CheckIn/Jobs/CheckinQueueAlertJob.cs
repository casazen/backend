using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.CheckIn.Services;
using Hangfire;

namespace Casazen.Infrastructure.CheckIn.Jobs;

public sealed class CheckinQueueAlertJob(CheckinQueueAlerts alerts, IFeatureFlags flags)
{
    public const int MaxAttempts = 5;

    [AutomaticRetry(Attempts = MaxAttempts, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task DeliverAsync(Guid orgId, Guid bookingId, string type, string userId, NotificationChannels channels, CancellationToken cancellationToken) =>
        flags.IsEnabled(FeatureFlags.CheckinQueue)
            ? alerts.DeliverDeferredAsync(orgId, bookingId, type, userId, channels, cancellationToken)
            : Task.CompletedTask;
}
