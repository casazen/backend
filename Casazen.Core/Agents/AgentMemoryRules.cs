using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

public static class AgentMemoryRules
{
    public const int MaxPerStep = 20;

    public const int MaxTextLength = 400;

    public const int MaxPerOrganization = 500;

    // A habit is shown to the person only after this many cases that agree: before that it may be chance.
    public const int CasesToPropose = 3;

    public const int RecheckDays = 180;

    public const int RecheckAnswerDays = 30;

    // How long a «no» keeps the same habit from being proposed again.
    public const int RejectedDays = 365;

    /// <summary>The row carries a date chosen by the person: at that date it ends, it is not checked again.</summary>
    public const string UntilReference = "until";

    /// <summary>The row was true and went back to be confirmed, because agreements with people change.</summary>
    public const string RecheckReference = "recheck";

    /// <summary>The count of a month: numbers the indications come from, never shown as a memory.</summary>
    public const string CountsReference = "counts";

    private static readonly Dictionary<AgentMemoryScope, string?> Subjects = new()
    {
        [AgentMemoryScope.Organization] = null,
        [AgentMemoryScope.Property] = AgentMemorySubjectTypes.Property,
        [AgentMemoryScope.Supplier] = AgentMemorySubjectTypes.Supplier,
        [AgentMemoryScope.Flow] = AgentMemorySubjectTypes.Flow,
    };

    /// <summary>The scopes a person writes in. The counts of the guests and the solved errors come only from CasaZen.</summary>
    public static bool IsWritable(AgentMemoryScope scope) => scope == AgentMemoryScope.Person || Subjects.ContainsKey(scope);

    public static bool Accepts(AgentMemoryScope scope, string? subjectType) => scope == AgentMemoryScope.Person
        ? subjectType is AgentMemorySubjectTypes.Member or AgentMemorySubjectTypes.Guest
        : Subjects.TryGetValue(scope, out var expected) && string.Equals(expected, subjectType, StringComparison.Ordinal);

    public static bool IsRechecked(AgentMemoryScope scope) => scope is AgentMemoryScope.Person or AgentMemoryScope.Supplier;

    public static DateTime? ExpiryOf(AgentMemoryScope scope, DateTime now) => IsRechecked(scope) ? now.AddDays(RecheckDays) : null;

    // A host who never invited anybody has no team row and follows «their» houses only, but there is nobody else to look after the organization.
    public static bool ReachesOrganization(AgentReach reach)
    {
        ArgumentNullException.ThrowIfNull(reach);
        return reach.PropertyIds is null || reach.IsAdministrator;
    }

    /// <summary>
    /// The lower comes first. A habit nobody confirmed is always last; among the others who speaks of something closer to the case wins: the flow, the person or the supplier,
    /// the house, then the whole organization.
    /// </summary>
    public static int Precedence(AgentMemoryScope scope, AgentMemoryTrust trust)
    {
        var level = scope switch
        {
            AgentMemoryScope.Flow => 0,
            AgentMemoryScope.Person or AgentMemoryScope.Supplier => 1,
            AgentMemoryScope.Property => 2,
            AgentMemoryScope.Organization => 3,
            AgentMemoryScope.Solutions => 4,
            _ => 5,
        };
        return trust switch
        {
            AgentMemoryTrust.Explicit => level * 2,
            AgentMemoryTrust.Confirmed => (level * 2) + 1,
            _ => 100 + level,
        };
    }
}
