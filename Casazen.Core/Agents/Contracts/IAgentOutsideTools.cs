using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// The functions of CasaZen for an assistant that is not CasaZen, connected with the account of a person: the same ones the flows use, with what that person may do in the app
/// today. A reading answers at once; whatever writes becomes a request that somebody has to accept inside CasaZen.
/// </summary>
public interface IAgentOutsideTools
{
    Task<IReadOnlyList<AgentOutsideTool>> ListAsync(AgentOutsideCaller caller, CancellationToken ct);

    /// <returns><c>null</c> when CasaZen has no function with this name.</returns>
    Task<AgentOutsideAnswer?> CallAsync(AgentOutsideCaller caller, string name, JsonElement input, CancellationToken ct);

    /// <summary>How a request ended, for who made it.</summary>
    /// <returns><c>null</c> when the person has no such request.</returns>
    Task<AgentOutsideAnswer?> FindAsync(AgentOutsideCaller caller, Guid requestId, CancellationToken ct);
}

/// <param name="MayWrite">The person let the assistant ask for writes too. It never replaces the permission of the person.</param>
public sealed record AgentOutsideCaller(Guid OrgId, string UserId, bool MayWrite);

/// <param name="Name">The name an assistant can call: the common ones do not accept a dot.</param>
public sealed record AgentOutsideTool(string Name, AgentToolDescriptor Tool);

public sealed record AgentOutsideAnswer(AgentOutsideStatus Status, string Code, JsonElement? Output = null, Guid? RequestId = null, DateTime? ExpiresAt = null)
{
    public bool IsError => Status is AgentOutsideStatus.Refused or AgentOutsideStatus.Failed or AgentOutsideStatus.WriteNotGranted;
}

public enum AgentOutsideStatus
{
    Done,
    Waiting,
    Refused,
    Failed,
    Expired,

    /// <summary>The assistant may only read: the person has to let it ask for writes.</summary>
    WriteNotGranted,
}

public static class AgentOutsideCodes
{
    public const string Waiting = "outside.waiting";
    public const string TooManyWaiting = "outside.too_many_waiting";
    public const string WriteNotGranted = "outside.write_not_granted";

    /// <summary>No administrator of the organization let the assistants in, or one of them changed their mind.</summary>
    public const string OrgOff = "outside.org_off";

    public const string AnswerTooLong = "outside.answer_too_long";
    public const string SaidNo = "outside.said_no";
    public const string Expired = "outside.expired";

    /// <summary>Between the request and the yes the amount changed: the yes was for the other one.</summary>
    public const string Changed = "outside.changed";

    /// <summary>The words were changed, but what would be done is still the first request.</summary>
    public const string NotEditable = "outside.not_editable";

    /// <summary>It was accepted, but nobody knows whether it was done.</summary>
    public const string Unsure = "outside.unsure";

    public const string NotFound = "outside.not_found";

    public static IReadOnlyList<string> All { get; } = [Waiting, TooManyWaiting, WriteNotGranted, OrgOff, AnswerTooLong, SaidNo, Expired, Changed, NotEditable, Unsure, NotFound];
}
