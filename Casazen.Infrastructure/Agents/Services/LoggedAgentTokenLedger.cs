using Casazen.Core.Agents.Contracts;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class LoggedAgentTokenLedger(ILogger<LoggedAgentTokenLedger> logger) : IAgentTokenLedger
{
    public Task RecordAsync(Guid orgId, string purpose, long tokens, CancellationToken ct)
    {
        logger.LogInformation("Org {OrgId} used {Tokens} AI tokens for {Purpose}", orgId, tokens, purpose);
        return Task.CompletedTask;
    }
}
