using Casazen.Core.Authorization;
using Casazen.Core.Payments.Services;

namespace Casazen.Core.Payments.Contracts;

public interface IPaymentReceivablesService
{
    Task<PaymentReceivableList> ListAsync(HostScope scope, PaymentReceivableQuery query, CancellationToken cancellationToken = default);
}
