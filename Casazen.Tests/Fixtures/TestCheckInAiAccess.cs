using Casazen.Core.Services;

namespace Casazen.Tests;

internal sealed class TestCheckInAiAccess(bool allowed = true) : ICheckInAiAccess
{
    public Task<bool> AllowsAsync(Guid orgId, CancellationToken ct) => Task.FromResult(allowed);
}
