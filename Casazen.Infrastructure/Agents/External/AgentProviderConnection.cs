using Microsoft.Extensions.AI;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// The library of one provider, ready for one call. <paramref name="Variants"/> writes the same request from the richest body to the plainest: providers refuse the
/// optional fields they do not know, so the call walks down until one is accepted.
/// </summary>
public sealed record AgentProviderConnection(IChatClient Client, string Endpoint, TimeSpan Timeout, Func<ChatOptions, IReadOnlyList<ChatOptions>> Variants);
