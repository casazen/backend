using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.GuestPortal.Services;
using Hangfire;

namespace Casazen.Infrastructure.GuestPortal.Jobs;

public sealed class GuestExtraHostAlertJob(GuestExtraHostAlerts alerts)
{
    public const int MaxAttempts = 5;

    [AutomaticRetry(Attempts = MaxAttempts, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task NotifyAsync(Guid orgId, Guid orderId, GuestExtraHostNotice notice, CancellationToken cancellationToken) =>
        alerts.NotifyAsync(orgId, orderId, notice, cancellationToken);

    [AutomaticRetry(Attempts = MaxAttempts, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task DeliverAsync(Guid orgId, Guid orderId, GuestExtraHostNotice notice, string userId, NotificationChannels channels,
        DateTime dueAtUtc, CancellationToken cancellationToken) =>
        alerts.DeliverDeferredAsync(orgId, orderId, notice, userId, channels, dueAtUtc, cancellationToken);
}
