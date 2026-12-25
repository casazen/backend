using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

public interface IUntrustedReader
{
    Task<JsonElement?> ReadAsync(Guid orgId, string content, string outputSchema, string purpose, CancellationToken ct);
}
