using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Outside;

public sealed class AgentOutsideTools(
    AppDbContext db,
    IAgentToolCatalog catalog,
    IAgentToolRunner runner,
    IAgentAccess access,
    IAgentOutsideAccess outside,
    AgentOutsideRequests requests,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    IOptions<AgentMcpOptions> options) : IAgentOutsideTools
{
    /// <summary>An assistant reads about 150,000 characters at most, and a long answer makes it lose the thread much earlier.</summary>
    public const int MaxAnswerLength = 60_000;

    public static string NameOf(string tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool.Replace('.', '_');
    }

    public async Task<IReadOnlyList<AgentOutsideTool>> ListAsync(AgentOutsideCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (!await outside.IsAllowedAsync(caller.OrgId, ct))
            return [];

        var modules = (await CommercialModuleAccess.ResolveAsync(db, caller.OrgId, configuration, ct)).Modules;
        if (!modules.Contains(CommercialAddon.Ai, StringComparer.Ordinal) || !await MayAsync(caller, HostPermissions.AgentsRead, ct))
            return [];

        var writes = caller.MayWrite && options.Value.AllowActions && await MayAsync(caller, HostPermissions.AgentsWrite, ct);
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);
        var tools = new List<AgentOutsideTool>();
        foreach (var tool in catalog.All)
        {
            if ((tool.Effect != AgentToolEffect.Read && !writes) || (tool.FeatureFlag is { } flag && !featureFlags.IsOn(flag)))
                continue;
            if (catalog.Find(tool.Name) is IAgentToolModule { Module: var module } && !modules.Contains(module, StringComparer.Ordinal))
                continue;
            if (!known.TryGetValue(tool.Permission, out var allowed))
                known[tool.Permission] = allowed = await MayAsync(caller, tool.Permission, ct);
            if (allowed)
                tools.Add(new AgentOutsideTool(NameOf(tool.Name), tool));
        }

        return tools;
    }

    public async Task<AgentOutsideAnswer?> CallAsync(AgentOutsideCaller caller, string name, JsonElement input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(name);

        if (!await outside.IsAllowedAsync(caller.OrgId, ct))
            return Refused(AgentOutsideCodes.OrgOff);
        if (catalog.All.FirstOrDefault(known => string.Equals(NameOf(known.Name), name, StringComparison.Ordinal)) is not { } tool)
            return null;
        if (!featureFlags.IsOn(FeatureFlags.AgentMcp))
            return Refused(AgentReasons.ToolDisabled);
        if (!await MayAsync(caller, tool.Effect == AgentToolEffect.Read ? HostPermissions.AgentsRead : HostPermissions.AgentsWrite, ct))
            return Refused(AgentReasons.ToolForbidden);

        if (tool.Effect != AgentToolEffect.Read)
        {
            return !options.Value.AllowActions ? Refused(AgentReasons.ToolDisabled)
                : !caller.MayWrite ? new AgentOutsideAnswer(AgentOutsideStatus.WriteNotGranted, AgentOutsideCodes.WriteNotGranted)
                : await requests.AskAsync(caller, tool, input, ct);
        }

        var result = await runner.RunAsync(tool.Name, new AgentToolCall(caller.OrgId, caller.UserId, null, $"outside:{Guid.NewGuid():N}", input, DryRun: false) { AskedNow = true }, LimitsFor(tool), ct);
        var answer = AnswerOf(result);
        return answer.Output?.GetRawText().Length > MaxAnswerLength ? Refused(AgentOutsideCodes.AnswerTooLong) : answer;
    }

    public async Task<AgentOutsideAnswer?> FindAsync(AgentOutsideCaller caller, Guid requestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return await outside.IsAllowedAsync(caller.OrgId, ct) ? await requests.FindAsync(caller, requestId, ct) : Refused(AgentOutsideCodes.OrgOff);
    }

    // One function at a time, and every write waits for its yes whatever the amount. The highest amount only keeps the question of the function, which says more than «it costs».
    internal static AgentExecutionLimits LimitsFor(AgentToolDescriptor tool) =>
        new(1, 0, AgentOrgSettings.HighestMaxAmount, AgentFlowLimits.DefaultCurrency, AgentAutonomy.Ask, [tool.Name], null);

    internal static AgentOutsideAnswer AnswerOf(AgentToolResult result) => new(
        result.Outcome switch
        {
            AgentStepOutcome.Ok => AgentOutsideStatus.Done,
            AgentStepOutcome.Failed => AgentOutsideStatus.Failed,
            _ => AgentOutsideStatus.Refused,
        },
        result.ReasonCode,
        result.Output is { } output ? Hidden(output) : null);

    internal static AgentOutsideAnswer Refused(string code) => new(AgentOutsideStatus.Refused, code);

    // As for the AI of CasaZen, no contact, document, bank detail or code goes out. The names of the people stay: outside nobody could put them back.
    private static JsonElement Hidden(JsonElement output)
    {
        var text = new AgentPromptShield().Protect(output.GetRawText());
        if (output.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return AgentJson.ToElement(text);

        return AgentJson.ToElement(JsonNode.Parse(text) is JsonObject answer && answer[AgentCitations.Member] is JsonObject amounts ? WithAmounts(answer, amounts) : JsonNode.Parse(text));
    }

    private static JsonNode? WithAmounts(JsonNode? value, JsonObject amounts) => value switch
    {
        JsonObject members => new JsonObject(members.Where(member => member.Value != amounts).Select(member => KeyValuePair.Create(member.Key, WithAmounts(member.Value, amounts)))),
        JsonArray items => new JsonArray([.. items.Select(item => WithAmounts(item, amounts))]),
        JsonValue text when text.TryGetValue<string>(out var reference) && amounts.TryGetPropertyValue(reference, out var amount) => amount?.DeepClone(),
        _ => value?.DeepClone(),
    };

    private Task<bool> MayAsync(AgentOutsideCaller caller, string permission, CancellationToken ct) => access.CanAsync(caller.OrgId, caller.UserId, permission, null, ct);
}
