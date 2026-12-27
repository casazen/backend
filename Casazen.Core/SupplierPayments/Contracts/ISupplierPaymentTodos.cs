using Casazen.Core.Authorization;
using Casazen.Core.ServiceRequests;

namespace Casazen.Core.SupplierPayments.Contracts;

/// <summary>
/// One job of a supplier seen from who pays it. <paramref name="Amount"/> is what the host pays, commission included, or <c>null</c> when nobody wrote a price.
/// <paramref name="LeavesByItself"/>: the card is charged when the supplier takes the job, whatever happened to that money since.
/// </summary>
public sealed record SupplierPaymentCase(
    Guid ServiceRequestId,
    Guid OrgId,
    Guid? PropertyId,
    string SupplierName,
    string Category,
    DateOnly? Day,
    decimal? Amount,
    string Currency,
    bool LeavesByItself,
    SupplierPaymentStanding Standing,
    SupplierWorkProof Proof)
{
    public bool IsReady => Standing == SupplierPaymentStanding.ToPay && Amount > 0;

    public DateTime? CompletedAt { get; init; }

    /// <summary>
    /// The same job on the day it was finished: a trial looks at jobs of the past, almost always paid since. One that starts from a late cleaning looks at them from the moment it
    /// was late, when the late one was not finished.
    /// </summary>
    public SupplierPaymentCase WhenFinished(DateTime? lateAt = null) =>
        lateAt is not null && !(CompletedAt <= lateAt) ? this with { Standing = SupplierPaymentStanding.NotFinished }
        : Standing == SupplierPaymentStanding.Paid ? this with { Standing = LeavesByItself ? SupplierPaymentStanding.StartsByItself : SupplierPaymentStanding.ToPay } : this;
}

/// <summary>The activity «Pronto da pagare»: the amount, how the work was left and the way to the page where the person pays. It moves no money and asks nothing to the payment service.</summary>
public interface ISupplierPaymentTodos
{
    /// <summary><c>null</c> when the job is not of this organization, is out of reach or is not paid by the host.</summary>
    Task<SupplierPaymentCase?> ReadAsync(HostScope scope, Guid serviceRequestId, CancellationToken ct);

    /// <summary>The finished jobs of a stay: the ones still open for who pays, or all of them when every one is settled.</summary>
    Task<IReadOnlyList<SupplierPaymentCase>> ReadStayAsync(HostScope scope, Guid bookingId, CancellationToken ct);

    /// <summary>The amount and how the work was left, in short words of the language of the organization.</summary>
    Task<SupplierPaymentWords> DescribeAsync(SupplierPaymentCase job, CancellationToken ct);

    /// <summary>One open activity for each job: asked again it is the same one, with the words of today.</summary>
    Task<Guid> RaiseAsync(SupplierPaymentCase job, CancellationToken ct);

    /// <summary>Closes the activities of the jobs that were paid, given back or disputed in the meantime.</summary>
    Task CloseSettledAsync(HostScope scope, CancellationToken ct);
}

public sealed record SupplierPaymentWords(string? Amount, string Proof);
