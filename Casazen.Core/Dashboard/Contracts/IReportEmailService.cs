using Casazen.Core.Dashboard.Entities;

namespace Casazen.Core.Dashboard.Contracts;

public sealed record ReportEmailRecipient(string UserId, string Email, bool IsYou);

public sealed record ReportEmailSettings(
    bool Enabled,
    string RecipientUserId,
    ReportEmailFrequency Frequency,
    ReportEmailParts Parts,
    DateOnly? NextSendOn,
    IReadOnlyList<ReportEmailRecipient> Recipients);

public sealed record ReportEmailChange(string RecipientUserId, ReportEmailFrequency Frequency, ReportEmailParts Parts);

public interface IReportEmailService
{
    Task<ReportEmailSettings> GetAsync(Guid orgId, string userId, CancellationToken cancellationToken = default);

    Task<ReportEmailSettings?> EnableAsync(Guid orgId, string userId, ReportEmailChange change, CancellationToken cancellationToken = default);

    Task<ReportEmailSettings> DisableAsync(Guid orgId, string userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> OpenDueDeliveriesAsync(DateOnly today, CancellationToken cancellationToken = default);

    Task DeliverAsync(Guid deliveryId, CancellationToken cancellationToken = default);
}
