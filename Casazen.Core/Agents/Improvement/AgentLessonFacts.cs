using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>What a lesson knows of its case: codes and identifiers of the organization, never the words of a guest.</summary>
public sealed record AgentLessonFacts(string Code, string SubjectType, Guid SubjectId, DateTime At)
{
    public string? StepKey { get; init; }

    /// <summary>1 is Monday, 7 is Sunday, as in the starts of the flows.</summary>
    public int? Weekday { get; init; }

    public Guid? SupplierId { get; init; }

    public Guid? PropertyId { get; init; }

    public Guid? BookingId { get; init; }

    /// <summary>The job of a supplier that opened the case: a correction is tried on the case as the flow saw it.</summary>
    public Guid? ServiceRequestId { get; init; }

    /// <summary>The fingerprint of the action that went wrong: the same action on the same case is the same mistake.</summary>
    public string? ActionHash { get; init; }

    public static AgentLessonFacts? FromStored(string json) => AgentJson.Read<AgentLessonFacts>(json);
}

/// <param name="Correction">What the person wrote while saying no.</param>
public sealed record AgentLessonFix(string Code, string? Correction = null)
{
    public const string PersonSaid = "person.said";
    public const string PersonRefused = "person.refused";
    public const string PersonDidIt = "person.did_it";
    public const string PersonUndid = "person.undid";
    public const string AnotherSupplier = "supplier.another";
    public const string CompleteData = "data.complete";
    public const string TryAgain = "tool.try_again";
    public const string ReviewFlow = "flow.review";

    public static AgentLessonFix? FromStored(string json) => AgentJson.Read<AgentLessonFix>(json);

    public static AgentLessonFix Of(AgentErrorKind kind, string code) => code switch
    {
        AgentLessonCodes.SupplierDeclined or AgentLessonCodes.WorkComplained => new(AnotherSupplier),
        AgentLessonCodes.ActionUndone => new(PersonUndid),
        Contracts.AgentReasons.ConfirmRejected => new(PersonRefused),
        Contracts.AgentReasons.TakenOver or Contracts.AgentReasons.CancelledByPerson => new(PersonDidIt),
        _ => kind switch
        {
            AgentErrorKind.MissingData => new(CompleteData),
            AgentErrorKind.Tool => new(TryAgain),
            _ => new(ReviewFlow),
        },
    };
}

public static class AgentLessonSignature
{
    /// <summary>The same mistake of the same flow: only cases with the same signature add up.</summary>
    public static string Of(Guid flowId, AgentErrorKind kind, string? tool, string condition) => Hash($"{flowId:N}|{ProblemOf(kind, tool, condition)}");

    /// <summary>The same mistake in any flow of the organization: what solved it once is worth trying again.</summary>
    public static string ProblemOf(AgentErrorKind kind, string? tool, string condition) => $"{kind}|{tool}|{condition}";

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
