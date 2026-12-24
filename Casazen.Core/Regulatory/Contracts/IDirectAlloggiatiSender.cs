namespace Casazen.Core.Regulatory.Contracts;

public interface IDirectAlloggiatiSender
{
    Task<DirectAlloggiatiSendOutcome> SendAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);

    Task<IReadOnlySet<Guid>> ReadyAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default);
}

public enum DirectAlloggiatiSendOutcome
{
    NotAvailable = 1,
    NotReady = 2,
    Accepted = 3,
    NotAccepted = 4,
    ToVerify = 5,
    Unreachable = 6,
}
