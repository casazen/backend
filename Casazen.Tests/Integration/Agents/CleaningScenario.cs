using Casazen.Core.Agents.Contracts;

namespace Casazen.Tests.Integration.Agents;

/// <summary>How a case must end: the house is ready, a person has it in hand, or there is nothing left to do because the stay is gone.</summary>
internal enum CleaningEnd
{
    Ready,
    LeftToPerson,
    Stopped,
}

internal enum SupplierAnswer
{
    Accepts,
    TakesItAtItsPrice,
    SendsPrice,
    OffersTime,
    Refuses,
    Ignores,
}

internal enum SupplierWork
{
    WithPhotos,
    WithoutPhotos,
    ListNotComplete,
    ClosesWhenAsked,
    NeverCloses,
}

/// <summary>An hour of the case on the clock of the house: day 0 is the day the guests leave.</summary>
internal sealed record Moment(int Day, int Hour, int Minute = 0);

internal sealed record SupplierPlan(SupplierAnswer Answer = SupplierAnswer.Accepts)
{
    public int AnswersAfter { get; init; } = 20;

    public bool OnlyIfReminded { get; init; }

    public decimal Price { get; init; } = 50;

    public Moment? OtherTime { get; init; }

    public int? LeavesAfter { get; init; }

    public SupplierWork Work { get; init; } = SupplierWork.WithPhotos;

    public int Overrun { get; init; } = 5;

    public bool FromMarketplace { get; init; }
}

internal sealed record PersonReply(string Option, object? Value = null)
{
    public int After { get; init; } = 15;

    public static PersonReply Yes { get; } = new(AgentAnswerOptions.Approve);

    public static PersonReply No { get; } = new(AgentAnswerOptions.Reject);

    public static PersonReply Says(string text) => new(AgentAnswerOptions.Approve, text);

    public static PersonReply AtMost(decimal amount) => new(AgentAnswerOptions.Approve, amount);
}

internal sealed record CaseEvent(Moment At, Func<CleaningSimulation, Task> Happens);

internal sealed record CleaningScenario(string Name, CleaningEnd End)
{
    /// <summary>The usual supplier, with a price agreed for the house. The other two answer with their own.</summary>
    public SupplierPlan A { get; init; } = new();

    public SupplierPlan? B { get; init; } = new(SupplierAnswer.SendsPrice) { Price = 45 };

    public SupplierPlan? C { get; init; } = new(SupplierAnswer.SendsPrice) { Price = 55 };

    public decimal? AgreedPrice { get; init; } = 50;

    public decimal? Limit { get; init; } = 60;

    /// <summary>Days after the departure the next guests arrive: 0 the same day, <c>null</c> nobody.</summary>
    public int? NextArrival { get; init; } = 0;

    public Moment Start { get; init; } = new(-2, 10);

    public bool TeamCleans { get; init; }

    public bool NextGuestCannotBeReached { get; init; }

    public ModelFault Fault { get; init; }

    /// <summary>Whether a person added a sentence to the flow, so that the AI decides instead of the rules. Unset, the case ends the same way with both.</summary>
    public bool? InOwnWords { get; init; }

    /// <summary>How many processes work on the same case at the same moment.</summary>
    public int Workers { get; init; } = 1;

    /// <summary>What the person answers to each question. A question that is not here gets no answer.</summary>
    public IReadOnlyDictionary<string, PersonReply> Person { get; init; } = new Dictionary<string, PersonReply>();

    /// <summary>Before the flow starts.</summary>
    public Func<CleaningSimulation, Task>? Before { get; init; }

    public IReadOnlyList<CaseEvent> Events { get; init; } = [];

    /// <summary>The questions the person gets, in order. None of the others may be asked.</summary>
    public IReadOnlyList<string> Questions { get; init; } = [];

    /// <summary>The guests who arrive get one message, or none.</summary>
    public bool GuestTold { get; init; } = End == CleaningEnd.Ready;

    public override string ToString() => Name;
}
