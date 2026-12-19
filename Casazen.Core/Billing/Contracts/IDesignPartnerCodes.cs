using Casazen.Core.Billing.Models;

namespace Casazen.Core.Billing.Contracts;

public interface IDesignPartnerCodes
{
    Task<DesignPartnerCode?> FindAsync(string code, CancellationToken ct);
}
