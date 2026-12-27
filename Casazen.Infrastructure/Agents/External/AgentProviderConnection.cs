using Microsoft.Extensions.AI;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// The library of one provider, ready for one call. <paramref name="Variants"/> writes the same request from the richest body to the plainest: providers refuse the
/// optional fields they do not know, so the call walks down until one is accepted.
/// </summary>
public sealed record AgentProviderConnection(IChatClient Client, string Endpoint, TimeSpan Timeout, Func<ChatOptions, IReadOnlyList<ChatOptions>> Variants)
{
    /// <summary>
    /// When the variants are one group for each form the answer can be held to, the last group with none: how many a group has, the same in each and in the same order. A refusal
    /// does not say what was refused, so the form is given up first and at no cost of a walk through the rest. Zero when the variants are one list.
    /// </summary>
    public int Levels { get; init; }
}
