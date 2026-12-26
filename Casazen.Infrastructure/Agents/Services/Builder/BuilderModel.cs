using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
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

/// <summary>One question to the model.</summary>
internal sealed record BuilderCall(BuilderContext Context, BuilderShape Shape, string System, IReadOnlyList<AgentModelMessage> Messages)
{
    public IReadOnlyList<AgentToolDescriptor> Tools { get; init; } = [];

    public int Round { get; init; } = 1;

    /// <summary>One correction of an answer that cannot be read is in this number.</summary>
    public int MaxCalls { get; init; } = 2;

    public AgentPlainWords PlainWords { get; init; }
}

/// <param name="Calls">How many times the provider was asked.</param>
internal sealed record BuilderAnswer<T>(T? Value, BuilderFailure Failure, int Tokens, int Calls)
    where T : class;

/// <summary>One structured answer of the model, with the real names put back: only here, in the server.</summary>
public sealed class BuilderModel(IEnumerable<IAgentModel> models, IOptions<AgentBuilderOptions> options)
{
    private static readonly HashSet<string> UnusableCodes = new(StringComparer.Ordinal)
    {
        AgentModelReasons.MalformedResponse, AgentModelReasons.UnknownTool, AgentModelReasons.InvalidArguments, AgentModelReasons.InvalidAnswer, AgentModelReasons.EmptyAnswer,
        AgentModelReasons.Refused,
    };

    internal async Task<BuilderAnswer<T>> AskAsync<T>(BuilderCall call, CancellationToken ct)
        where T : class
    {
        var reply = await DecideAsync(call, ct);
        var tokens = reply.PromptTokens + reply.CompletionTokens;
        if (reply is not { Kind: AgentModelReplyKind.Structured, Arguments: { } json })
            return new BuilderAnswer<T>(null, FailureOf(reply), tokens, reply.Calls);

        var value = ReadAnswer<T>(json);
        return new BuilderAnswer<T>(value, value is null ? BuilderFailure.Unusable : BuilderFailure.None, tokens, reply.Calls);
    }

    internal async Task<AgentModelReply> DecideAsync(BuilderCall call, CancellationToken ct)
    {
        if (models.LastOrDefault() is not { } model)
            return new AgentModelReply(AgentModelReplyKind.Unavailable, AgentModelReasons.NotConfigured, null, null, null, 0, 0, ProviderConfigured: false);

        var (context, shape) = (call.Context, call.Shape);
        return await model.DecideAsync(
            new AgentModelRequest(context.OrgId, call.System, call.Messages, call.Tools, shape.Schema, shape.Tier, Math.Min(shape.MostTokens, options.Value.MaxOutputTokens), context.Purpose)
            {
                ResponseOutline = shape.Outline,
                MaxCalls = call.MaxCalls,
                PlainWords = call.PlainWords,
                Label = new AgentModelCallLabel(context.Subject, shape.Stage, call.Round),
            },
            ct);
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
