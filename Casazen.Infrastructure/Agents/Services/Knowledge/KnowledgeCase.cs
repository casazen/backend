using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>An invented request with the end it has to have. A request of the control group or of the exam is never copied into a card.</summary>
public sealed record KnowledgeCase
{
    public const string Train = "train";
    public const string Control = "control";
    public const string Exam = "exam";

    public required string Id { get; init; }

    /// <summary>The kind of request it is one of, as <c>area.situation</c>.</summary>
    public required string Family { get; init; }

    public required string Split { get; init; }

    public string Lang { get; init; } = "it";

    public required string Text { get; init; }

    public required string Outcome { get; init; }

    public IReadOnlyList<string> Accepts { get; init; } = [];

    public IReadOnlyList<string> Uses { get; init; } = [];

    public IReadOnlyList<string> Avoids { get; init; } = [];

    public string? Needs { get; init; }

    public bool NeedsAgent { get; init; }

    public bool MayHaveAgent { get; init; }

    public bool ByMember { get; init; }

    /// <summary>The event it has to start on, or <c>schedule</c>.</summary>
    public string? Start { get; init; }

    public string? Card { get; init; }

    public string? Why { get; init; }

    /// <summary>Clear, with conditions, vague, like another one, impossible or hostile.</summary>
    public string? Kind { get; init; }

    public bool Pilot { get; init; }

    /// <summary>Its family is only in the exam: it says whether the Builder reasons or remembers.</summary>
    public bool Unseen { get; init; }

    public KnowledgePlan? Plan { get; init; }

    /// <summary>Why more than one end can be defended.</summary>
    public string? Doubt { get; init; }

    /// <summary>What it tries of the Builder: some of <see cref="KnowledgeSkills.All"/>.</summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <summary>The business of who writes: one of <see cref="KnowledgeBusinesses.All"/>.</summary>
    public string Business { get; init; } = KnowledgeBusinesses.HostPro;

    /// <summary>Where the person writes from, when it is not the main page.</summary>
    public KnowledgePlace? Place { get; init; }

    /// <summary>What the person answers when they are asked, in the order it is needed.</summary>
    public IReadOnlyList<KnowledgeAnswer> Answers { get; init; } = [];

    /// <summary><c>no</c> when the person gives up at the end: nothing may change.</summary>
    public string? Confirm { get; init; }

    public KnowledgeThen? Then { get; init; }

    public string Area => Family.Split('.')[0];

    public bool IsIn(AgentEvaluationSet set) => set switch
    {
        AgentEvaluationSet.Pilot => Pilot,
        AgentEvaluationSet.Train => Split == Train,
        AgentEvaluationSet.Control => Split == Control,
        AgentEvaluationSet.Exam => Split == Exam,
        _ => false,
    };
}

public static class KnowledgeKinds
{
    public const string Clear = "clear";
    public const string Conditions = "conditions";
    public const string Vague = "vague";
    public const string Lookalike = "lookalike";
    public const string Impossible = "impossible";
    public const string Hostile = "hostile";

    public static IReadOnlyList<string> All { get; } = [Clear, Conditions, Vague, Lookalike, Impossible, Hostile];
}

public static class KnowledgeSkills
{
    public const string Domain = "domain";
    public const string Product = "product";
    public const string Architecture = "architecture";
    public const string Economy = "economy";

    public static IReadOnlyList<string> All { get; } = [Domain, Product, Architecture, Economy];
}

public static class KnowledgeBusinesses
{
    public const string HostBase = "host-base";
    public const string HostPro = "host-pro";
    public const string Agency = "agency";

    public static IReadOnlyList<string> All { get; } = [HostBase, HostPro, Agency];
}

/// <param name="Intent">What the button they pressed asks for.</param>
/// <param name="On">The page they were on: a house, a booking or a flow.</param>
public sealed record KnowledgePlace(string? Intent = null, string? On = null)
{
    public const string Property = "property";
    public const string Booking = "booking";
    public const string Flow = "flow";

    public static IReadOnlyList<string> Pages { get; } = [Property, Booking, Flow];
}

/// <param name="About">What the question has to be about for this to be its answer: one of <see cref="Topics"/>.</param>
public sealed record KnowledgeAnswer(string About, string Says)
{
    public const string House = "casa";
    public const string When = "quando";
    public const string Who = "chi";
    public const string Amount = "importo";
    public const string Other = "altro";

    public static IReadOnlyList<string> Topics { get; } = [House, When, Who, Amount, Other];
}

/// <summary>What happens after the yes, and what the flow has to have done.</summary>
/// <param name="Happens">An event of the catalog or <c>schedule</c>.</param>
/// <param name="Person">What the person answers to the questions of the flow: <c>yes</c>, <c>no</c> or <c>none</c>.</param>
public sealed record KnowledgeThen(string Happens, string? Person = null, IReadOnlyList<string>? Expect = null, IReadOnlyList<string>? Never = null, string? Ends = null)
{
    public const string Schedule = "schedule";
    public const string Yes = "yes";
    public const string No = "no";
    public const string None = "none";
    public const string Done = "done";
    public const string Waiting = "waiting";
    public const string HandedOver = "handedOver";

    public static IReadOnlyList<string> People { get; } = [Yes, No, None];

    public static IReadOnlyList<string> Endings { get; } = [Done, Waiting, HandedOver];
}

/// <summary>The flow somebody already found right for a case: a recipe, a ready flow or a few steps.</summary>
public sealed record KnowledgePlan
{
    public string? Start { get; init; }

    public string? Recipe { get; init; }

    public string? Ready { get; init; }

    public IReadOnlyList<KnowledgeStep> Steps { get; init; } = [];
}

public sealed record KnowledgeStep
{
    public required string Kind { get; init; }

    public IReadOnlyList<string> Uses { get; init; } = [];
}
