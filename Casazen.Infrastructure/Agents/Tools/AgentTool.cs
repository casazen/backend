using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>
/// A tool with its input already read. To add one: derive from this class, register it with <c>AddAgentTool</c>, write its words (<c>AgentTool…</c>, <c>AgentTool…Detail</c>,
/// <c>AgentToolNews…V1</c>) in both languages and publish its fingerprint in the tests. A change of the input, of the effect or of the permission is a new version, in a new class
/// next to the old one.
/// <para>What a tool returns is read by the AI: identifiers, dates, amounts and states. Never a name, a contact, a code of a booking or a text somebody else wrote.</para>
/// </summary>
public abstract class AgentTool<TInput> : IAgentTool
    where TInput : class
{
    public abstract AgentToolDescriptor Descriptor { get; }

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        return ExecuteAsync(call.Input.Deserialize<TInput>(AgentJson.Options)!, call, ct);
    }

    protected abstract Task<AgentToolResult> ExecuteAsync(TInput input, AgentToolCall call, CancellationToken ct);

    protected static AgentToolResult Done(object output, string reason = AgentReasons.Done) => new(AgentStepOutcome.Ok, reason, AgentJson.ToElement(output));

    protected static AgentToolResult Refused(string code, object? output = null) => new(AgentStepOutcome.Rejected, code, output is null ? null : AgentJson.ToElement(output));

    /// <summary>A trial of a whole flow, where nothing was done before and nothing will come after: it is not the look a real write takes at itself before it starts.</summary>
    protected static bool IsTrial(AgentToolCall call) => call is { DryRun: true, RunId: null, AskedNow: false };

    /// <summary>
    /// A trial on a stay that is over goes back to before anybody was asked, so that it shows the whole work. When the work it starts from is already there, it looks at the job
    /// as the supplier left it.
    /// </summary>
    protected static CleaningLook LookOf(AgentToolCall call) =>
        !IsTrial(call) ? CleaningLook.AsItIs : call.OfAJob ? CleaningLook.AsTheJobWasLeft : CleaningLook.BeforeTheDeparture;
}

/// <summary>The hours of a house as its people say them. The AI reads and writes only these: it does not have to know an offset.</summary>
public static class HouseTime
{
    public const string Format = "yyyy-MM-dd'T'HH:mm";

    public static string? Of(DateTime? utc, string? timeZone) =>
        utc is { } moment
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(moment, DateTimeKind.Utc), RomeCalendar.ZoneOf(timeZone)).ToString(Format, CultureInfo.InvariantCulture)
            : null;

    public static DateTime? Parse(string? local) =>
        DateTime.TryParseExact(local, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    public static DateTime ToUtc(DateTime local, string? timeZone) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local), RomeCalendar.ZoneOf(timeZone));
}
