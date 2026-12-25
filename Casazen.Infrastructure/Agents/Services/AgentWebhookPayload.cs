using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>What a webhook step sends. Unless an administrator said yes to the data of the guests, people, contacts, documents and codes are replaced before anything leaves.</summary>
public sealed partial class AgentWebhookPayload(IAgentNameDirectory directory, IAgentSubjects subjects)
{
    public const int MaxBytes = 64 * 1024;
    public const string Type = "flow.step";

    private const string Person = "[persona]";

    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The same step gives the same body at every attempt, so the service that receives it twice can tell.</summary>
    public async Task<byte[]> BuildAsync(AgentStepContext context, string id, bool withGuests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var wanted = context.Step.Input;
        var body = AgentJson.ToElement(new
        {
            id,
            type = Type,
            createdAt = context.Memory.StartedAt ?? context.Now,
            flow = new { id = context.FlowId, name = context.FlowName },
            step = context.Step.Key,
            @case = new { type = context.Subject.Type, id = context.Subject.Id, propertyId = context.Subject.PropertyId, bookingId = context.Subject.BookingId },
            data = context.Outputs.Where(output => wanted.Count == 0 || wanted.Contains(output.Key))
                .OrderBy(output => output.Key, StringComparer.Ordinal).ToDictionary(output => output.Key, output => output.Value),
        });
        return withGuests ? Encoding.UTF8.GetBytes(AgentJson.Serialize(body)) : await WithoutPeopleAsync(context, body, ct);
    }

    private async Task<byte[]> WithoutPeopleAsync(AgentStepContext context, JsonElement body, CancellationToken ct)
    {
        var shield = new AgentPromptShield();
        shield.Know(await subjects.PeopleAsync(context.OrgId, context.Subject, ct));
        shield.Know(AgentPeopleMembers.ValuesOf(body).Select(name => new AgentPromptPerson(AgentPersonKind.Guest, name)));
        var text = AgentJson.Serialize(body);
        var terms = shield.Learn([text, string.Join('\n', Names(body).Distinct(StringComparer.Ordinal))]);
        if (terms.Count > 0)
            shield.KnowFromDirectory(await directory.FindAsync(context.OrgId, terms, ct));

        using var hidden = JsonDocument.Parse(shield.Protect(text));
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
            Write(writer, hidden.RootElement, shield);
        return buffer.ToArray();
    }

    private static IEnumerable<string> Names(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member => Names(member.Value).Prepend(member.Name)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Names),
        _ => [],
    };

    // A script can use a person as the name of a member («{ "Maria Rossi": 2 }»), where the shield does not look.
    private static void Write(Utf8JsonWriter writer, JsonElement value, AgentPromptShield shield, bool isPerson = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in value.EnumerateObject())
                {
                    writer.WritePropertyName(shield.Protect(member.Name));
                    Write(writer, member.Value, shield, AgentPeopleMembers.IsPerson(value, member.Name, isPerson));
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    Write(writer, item, shield, isPerson);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when isPerson && AgentPeopleMembers.IsName(value) && !Numbered().IsMatch(value.GetString()!):
                writer.WriteStringValue(Person);
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex(@"^\[[a-z]+_\d{1,5}(?:_\d{1,5})?\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Numbered();
}
