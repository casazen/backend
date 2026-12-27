using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The finished jobs a case is about. The end of a job done for a stay opens the case of the stay, where more suppliers may have worked; the end of any other job opens its own.
/// </summary>
public sealed class SupplierPaymentJobs(ISupplierPaymentTodos payments)
{
    public async Task<IReadOnlyList<SupplierPaymentCase>> FinishedAsync(HostScope scope, AgentSubject subject, IReadOnlyList<Guid>? houses, bool trial, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);

        var jobs = subject.Type == AgentSubjectTypes.ServiceRequest
            ? await payments.ReadAsync(scope, subject.Id, ct) is { } job ? [job] : []
            : subject.BookingId is { } stay ? await payments.ReadStayAsync(scope, stay, ct) : [];
        return
        [
            .. jobs.Select(job => trial ? job.WhenFinished(subject.LateAt) : job)
                .Where(job => job.Standing != SupplierPaymentStanding.NotFinished && (houses is null || (job.PropertyId is { } house && houses.Contains(house)))),
        ];
    }
}
