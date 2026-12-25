using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

/// <summary>What a release did to one function a flow uses. <paramref name="Used"/> is <c>null</c> when the version of the flow is no longer there, <paramref name="Latest"/> when nothing took its place.</summary>
public sealed record AgentFunctionChange(string Name, int UsedVersion, AgentToolDescriptor? Used, AgentToolDescriptor? Latest)
{
    public bool StillThere => Used is not null;

    /// <summary>
    /// The new version may do more, asks for another permission, or asks the person less: nobody turns it on in the place of the owner. When the old one is gone there is nothing to
    /// compare with, so the answer is yes.
    /// </summary>
    public bool NeedsConsent =>
        Used is null || Latest is null
        || Latest.Effect > Used.Effect
        || Latest.Confirmation < Used.Confirmation
        || !string.Equals(Latest.Permission, Used.Permission, StringComparison.Ordinal);

    /// <summary>Every call written for the version in use is also a call of the latest one, so the code that makes it stays as it is.</summary>
    public bool TakesTheSameCalls =>
        Used is not null && Latest is not null && string.Equals(Used.Name, Latest.Name, StringComparison.Ordinal) && Accepts(Latest.InputSchema, Used.InputSchema);

    private static bool Accepts(string latest, string used)
    {
        using var after = JsonDocument.Parse(latest);
        using var before = JsonDocument.Parse(used);
        return Accepts(after.RootElement, before.RootElement);
    }

    // Only the changes that cannot refuse an old call are told apart: a member more, a member no longer required, a choice more. Anything else counts as different.
    private static bool Accepts(JsonElement after, JsonElement before)
    {
        if (after.ValueKind != JsonValueKind.Object || before.ValueKind != JsonValueKind.Object)
            return Same(after, before);

        foreach (var name in Keywords(after).Union(Keywords(before), StringComparer.Ordinal))
        {
            var (now, then) = (Member(after, name), Member(before, name));
            var accepted = name switch
            {
                "properties" when IsClosed(before) =>
                    then is null || (now is { } members && then.Value.EnumerateObject().All(old => Member(members, old.Name) is { } same && Accepts(same, old.Value))),
                "required" => now is null || Texts(now).IsSubsetOf(Texts(then)),
                "enum" => now is null || (then is not null && Values(then).IsSubsetOf(Values(now))),
                "items" => now is null || (then is { } items && Accepts(now.Value, items)),
                _ => now is { } a && then is { } b && Same(a, b),
            };
            if (!accepted)
                return false;
        }

        return true;
    }

    // Where any member could be written, a member that is now described may refuse one that went through.
    private static bool IsClosed(JsonElement schema) => Member(schema, "additionalProperties") is { ValueKind: JsonValueKind.False };

    private static IEnumerable<string> Keywords(JsonElement schema) =>
        schema.EnumerateObject().Select(member => member.Name).Where(name => name is not ("description" or "title" or "examples" or "$comment"));

    private static JsonElement? Member(JsonElement value, string name) => value.TryGetProperty(name, out var member) ? member : null;

    private static HashSet<string> Texts(JsonElement? list) =>
        list is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal) : [];

    private static HashSet<string> Values(JsonElement? list) =>
        list is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Select(item => item.GetRawText()).ToHashSet(StringComparer.Ordinal) : [];

    private static bool Same(JsonElement a, JsonElement b) => string.Equals(AgentJson.Fingerprint(string.Empty, a), AgentJson.Fingerprint(string.Empty, b), StringComparison.Ordinal);
}
