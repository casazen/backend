using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

public enum BuilderFailure
{
    None,
    OutOfCredit,
    Unavailable,

    /// <summary>The model answered, and its answer could not be used.</summary>
    Unusable,
}

public sealed record BuilderAnswer<T>(T? Value, BuilderFailure Failure, int Tokens)
    where T : class;

/// <summary>One structured answer of the model, with the real names put back: only here, in the server.</summary>
public sealed class BuilderModel(IEnumerable<IAgentModel> models, IOptions<AgentBuilderOptions> options)
{
    private static readonly HashSet<string> UnusableCodes = new(StringComparer.Ordinal)
    {
        AgentModelReasons.MalformedResponse, AgentModelReasons.UnknownTool, AgentModelReasons.InvalidArguments, AgentModelReasons.InvalidAnswer, AgentModelReasons.EmptyAnswer,
        AgentModelReasons.Refused,
    };

    public async Task<BuilderAnswer<T>> AskAsync<T>(Guid orgId, string system, IReadOnlyList<AgentModelMessage> messages, string schema, string purpose, CancellationToken ct)
        where T : class
    {
        var reply = await DecideAsync(orgId, system, messages, [], schema, purpose, ct);
        var tokens = reply.PromptTokens + reply.CompletionTokens;
        if (reply is not { Kind: AgentModelReplyKind.Structured, Arguments: { } json })
            return new BuilderAnswer<T>(null, FailureOf(reply), tokens);

        var value = ReadAnswer<T>(json);
        return new BuilderAnswer<T>(value, value is null ? BuilderFailure.Unusable : BuilderFailure.None, tokens);
    }

    public async Task<AgentModelReply> DecideAsync(
        Guid orgId, string system, IReadOnlyList<AgentModelMessage> messages, IReadOnlyList<AgentToolDescriptor> tools, string schema, string purpose, CancellationToken ct)
    {
        if (models.LastOrDefault() is not { } model)
            return new AgentModelReply(AgentModelReplyKind.Unavailable, AgentModelReasons.NotConfigured, null, null, null, 0, 0, ProviderConfigured: false);

        return await model.DecideAsync(new AgentModelRequest(orgId, system, messages, tools, schema, AiModelTier.Standard, options.Value.MaxOutputTokens, purpose), ct);
    }

    /// <summary>Puts the names back in every text. What cannot be put back is dropped by <see cref="BuilderRefs.InText"/>, which everything a person reads goes through.</summary>
    public static T? ReadAnswer<T>(JsonElement json)
        where T : class
    {
        var restored = AgentPromptShield.Current is { } shield ? shield.Restore(json).Value : json;
        return AgentJson.Read<T>(restored.GetRawText());
    }

    public static BuilderFailure FailureOf(AgentModelReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return reply.Kind switch
        {
            AgentModelReplyKind.OutOfCredit => BuilderFailure.OutOfCredit,
            AgentModelReplyKind.Unavailable when reply.Text is null || !UnusableCodes.Contains(reply.Text) => BuilderFailure.Unavailable,
            _ => BuilderFailure.Unusable,
        };
    }
}
