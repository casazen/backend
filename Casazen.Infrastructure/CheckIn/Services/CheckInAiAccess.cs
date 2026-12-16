using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public sealed class CheckInAiAccess(AppDbContext db, IConfiguration configuration) : ICheckInAiAccess
{
    public Task<bool> AllowsAsync(Guid orgId, CancellationToken ct) =>
        CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct);
}
