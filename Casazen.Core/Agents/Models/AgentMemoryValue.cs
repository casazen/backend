namespace Casazen.Core.Agents.Models;

/// <summary>
/// What a memory says: the words of who wrote it in <see cref="Text"/>, or a <see cref="Code"/> with its <see cref="Facts"/> when CasaZen noticed it, so it is read in the
/// language of who opens the page.
/// </summary>
public sealed record AgentMemoryValue
{
    public static AgentMemoryValue Empty { get; } = new();

    public string? Text { get; init; }

    public string? Code { get; init; }

    public IReadOnlyDictionary<string, string>? Facts { get; init; }

    public static AgentMemoryValue Of(string text) => new() { Text = text };

    public static AgentMemoryValue Noticed(string code, IReadOnlyDictionary<string, string> facts) => new() { Code = code, Facts = facts };

    public static AgentMemoryValue FromStored(string json) => AgentJson.Read<AgentMemoryValue>(json) ?? Empty;

    public string ToJson() => AgentJson.Serialize(this);
}

public static class AgentMemoryCodes
{
    public const string SupplierDayOff = "supplier.dayOff";

    public const string CheckOutTime = "property.checkOutTime";

    public const string GuestRequest = "guests.request";

    public const string FlowSolved = "flow.solved";

    public const string BuilderCorrected = "builder.corrected";

    public const string BuilderAccepted = "builder.accepted";

    public const string BuilderAnswer = "builder.answer";

    public const string BuilderChoice = "builder.choice";

    public const string BuilderRefused = "builder.refused";

    public const string BuilderStopped = "builder.stopped";
}

public static class AgentMemorySubjectTypes
{
    public const string Property = "property";

    public const string Supplier = "supplier";

    public const string Member = "member";

    public const string Guest = "guest";

    public const string Flow = "flow";
}
