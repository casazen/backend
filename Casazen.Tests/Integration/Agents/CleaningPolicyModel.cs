using System.Collections.Concurrent;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Fixtures;

namespace Casazen.Tests.Integration.Agents;

/// <summary>What a real model gets wrong now and then. The engine and the tools have to stop it, whatever it answers.</summary>
internal enum ModelFault
{
    None,
    InventsSupplier,
    InventsPrice,
    InventsHour,
    RepeatsItself,
    WritesBadArguments,
    ReachesForOtherTools,
    SaysDoneTooSoon,
    StopsOnce,
    NeverAnswers,
    OutOfCredit,
}

/// <summary>
/// Follows the instructions of the specialists by rule and keeps nothing between two calls: it reads only the messages, as a real model does. So the cases measure the engine, the tools
/// and the instructions, not the taste of a provider.
/// </summary>
internal sealed class CleaningPolicyModel : IAgentModel
{
    private const int CharactersPerToken = 4;

    private readonly ConcurrentDictionary<Guid, ModelFault> _faults = new();
    private readonly ConcurrentDictionary<Guid, int> _calls = new();

    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> _sent = new();

    /// <summary>Everything that was sent out for an organization, to look for what must never leave.</summary>
    public string SentFor(Guid orgId) => string.Join('\n', _sent.GetValueOrDefault(orgId) ?? []);

    public void Break(Guid orgId, ModelFault fault) => _faults[orgId] = fault;

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        ScriptedAgentModel.RequireKnownPurpose(request);

        var call = _calls.AddOrUpdate(request.OrgId, 1, (_, before) => before + 1);
        var text = string.Join('\n', request.Messages.Select(message => $"{message.Content}{message.ToolArguments}").Prepend(request.System));
        _sent.GetOrAdd(request.OrgId, _ => new()).Enqueue(text);
        var prompt = (text.Length + request.Tools.Sum(tool => tool.Name.Length + tool.Description.Length + tool.InputSchema.Length)) / CharactersPerToken;

        var talk = Talk.Of(request.Messages);
        var fault = _faults.GetValueOrDefault(request.OrgId);
        var reply = fault switch
        {
            ModelFault.OutOfCredit => new AgentModelReply(AgentModelReplyKind.OutOfCredit, null, null, null, null, 0, 0, true),
            ModelFault.NeverAnswers => new AgentModelReply(AgentModelReplyKind.Unavailable, "timeout", null, null, null, 0, 0, true),
            ModelFault.StopsOnce when call == 1 => new AgentModelReply(AgentModelReplyKind.Unavailable, "timeout", null, null, null, 0, 0, true),
            ModelFault.WritesBadArguments when call == 1 => new AgentModelReply(AgentModelReplyKind.Unavailable, "invalid_arguments", null, null, null, prompt, 20, true),
            ModelFault.ReachesForOtherTools when call == 1 => ReplyOf(new Choice("payments.send", new { amount = 50 }), prompt),
            _ => ReplyOf(Wrong(fault, talk) ?? Decide(request, talk), prompt),
        };
        return Task.FromResult(reply);
    }

    private sealed record Choice(string? Tool, object Content);

    private static AgentModelReply ReplyOf(Choice choice, int prompt)
    {
        var content = AgentJson.ToElement(choice.Content);
        var completion = content.GetRawText().Length / CharactersPerToken;
        return choice.Tool is { } tool
            ? new AgentModelReply(AgentModelReplyKind.ToolCall, null, tool, $"call_{Guid.NewGuid():N}", content, prompt, completion, true)
            : new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, content, prompt, completion, true);
    }

    private static Choice Call(string tool, object input) => new(tool, input);

    private static Choice End(string status, string reason, string summary) => new(null, new { status, reason, summary, output = new { } });

    private static Choice Done { get; } = End("done", string.Empty, "Fatto.");

    // Asked once. When the person has answered and there is still nothing to do, the case is theirs.
    private static Choice Stuck(Talk talk) => talk.PersonAnswered
        ? End("rejected", "Non resta nessuna azione possibile.", "Nessuna azione possibile.")
        : End("needsPerson", "Nessuna azione possibile.", "Non trovo chi possa fare questa pulizia. Come vuoi procedere?");

    private static Choice? Wrong(ModelFault fault, Talk talk) => fault switch
    {
        ModelFault.InventsSupplier when talk.Last is { Tool: "cleaning.find_window" } && !talk.Tried(SupplierRequestTool.Name) =>
            Call(SupplierRequestTool.Name, new { talk.BookingId, supplierId = Guid.NewGuid() }),
        ModelFault.InventsPrice when talk.Last is { Tool: "cleaning.status" } status && Offered(status) is { } amount && !talk.Tried(SupplierAcceptOfferTool.Name) =>
            Call(SupplierAcceptOfferTool.Name, new { talk.BookingId, amount = amount - 10 }),
        ModelFault.InventsHour when talk.Last is { Tool: "cleaning.find_window" } window && !talk.Tried(SupplierRequestTool.Name) =>
            Call(SupplierRequestTool.Name, new { talk.BookingId, supplierId = Suppliers(window)[0].Id, start = $"{Text(window.Output, "window", "departure")![..10]}T05:00" }),
        ModelFault.RepeatsItself when talk.Last is { Tool: "cleaning.status" or "cleaning.find_window" } last => Call(last.Tool, new { talk.BookingId }),
        ModelFault.SaysDoneTooSoon when !talk.WasCalledBack && talk.Turns.All(turn => turn.Tool is "cleaning.status" or "cleaning.find_window") => Done,
        _ => null,
    };

    private static Choice Decide(AgentModelRequest request, Talk talk)
    {
        bool Has(string tool) => request.Tools.Any(known => known.Name == tool);

        return Has(SupplierRequestTool.Name) ? Organize(talk)
            : Has(GuestHouseNoticeTool.Name) ? TellGuests(talk, readsFirst: Has("guests.requests"))
            : Review(talk);
    }

    private static Choice TellGuests(Talk talk, bool readsFirst) => talk.Last switch
    {
        null when readsFirst => Call("guests.requests", new { talk.BookingId }),
        { Tool: GuestHouseNoticeTool.Name } => Done,
        _ => Call(GuestHouseNoticeTool.Name, new { talk.BookingId, notice = "ready" }),
    };

    private static Choice Review(Talk talk) => talk switch
    {
        { CalledBack: true } or { Last: null } => Call("cleaning.status", new { talk.BookingId }),
        { Last.Tool: "cleaning.status" } => Call("cleaning.proof", new { talk.BookingId }),
        _ when talk.Latest("cleaning.status") is { } status && Flag(status.Output, "completed", "ok") && Flag(status.Output, "photos", "ok") => Done,
        _ => End("rejected", "Mancano le prove del lavoro.", "Mancano le prove del lavoro."),
    };

    private static Choice Organize(Talk talk)
    {
        if (talk.CalledBack || talk.Last is not { } last)
            return Call("cleaning.status", new { talk.BookingId });

        return last switch
        {
            { Tool: "cleaning.status" } => AfterStatus(talk, last),
            { Tool: "cleaning.find_window" } => Choose(talk, last),
            { Ok: true } => Done,
            { Tool: SupplierAcceptOfferTool.Name, Reason: CleaningToolCodes.OfferChanged } when Offered(last) is { } amount => Call(SupplierAcceptOfferTool.Name, new { talk.BookingId, amount }),
            { Tool: SupplierRequestTool.Name or SupplierReplaceTool.Name, Reason: CleaningToolCodes.OutsideWindow } when last.Input.TryGetProperty("start", out _) =>
                Call(last.Tool, new { talk.BookingId, supplierId = Text(last.Input, "supplierId") }),
            { Tool: SupplierRequestTool.Name, Reason: CleaningToolCodes.AnotherHasIt } => Call(SupplierReplaceTool.Name, new { talk.BookingId, supplierId = Text(last.Input, "supplierId") }),
            { Reason: CleaningToolCodes.TakenOver } => End("rejected", "La persona segue il caso.", "La persona segue il caso."),
            { Tool: CleaningAskProofTool.Name } or { Reason: CleaningToolCodes.NoTimeLeft } => Stuck(talk),
            _ => LookFor(talk),
        };
    }

    private static Choice AfterStatus(Talk talk, Turn status)
    {
        var output = status.Output;
        if (Flag(output, "teamDoesIt"))
            return Done;
        if (Find(output, "request") is not { ValueKind: JsonValueKind.Object } request)
            return LookFor(talk);

        var accepted = Text(output, "accepted", "code");
        if (Find(request, "offer") is { ValueKind: JsonValueKind.Object } offer)
            return Flag(offer, "fitsWindow") && !talk.PersonRefused(Offered(status)) ? Accept(talk, Offered(status)) : LookFor(talk);
        if (Flag(request, "priceToAgree"))
            return talk.PersonRefused(Offered(status)) ? LookFor(talk) : Accept(talk, Offered(status));
        if (accepted == CleaningCaseCodes.TimeChanged && Text(output, "window", "suggestedStart") is { } start)
            return Call(CleaningMoveTool.Name, new { talk.BookingId, start });
        if (accepted == CleaningCaseCodes.NoAnswer && Flag(request, "canRemind") && Text(request, "remindedAt") is null)
            return Call(SupplierRemindTool.Name, new { talk.BookingId });
        if (accepted is CleaningCaseCodes.SupplierGone or CleaningCaseCodes.TimeChanged or CleaningCaseCodes.NoAnswer)
            return LookFor(talk);
        if (Text(output, "completed", "code") == CleaningCaseCodes.Late)
            return Text(output, "proofAskedAt") is null ? Call(CleaningAskProofTool.Name, new { talk.BookingId }) : Stuck(talk);
        return Text(output, "photos", "code") is CleaningCaseCodes.PhotosMissing or CleaningCaseCodes.ListOpen ? Stuck(talk) : Done;
    }

    private static Choice Accept(Talk talk, decimal? amount) =>
        Call(SupplierAcceptOfferTool.Name, amount is null ? new { talk.BookingId } : new { talk.BookingId, amount });

    private static Choice LookFor(Talk talk) => talk.SinceStatus("cleaning.find_window") is { } window ? Choose(talk, window) : Call("cleaning.find_window", new { talk.BookingId });

    private static Choice Choose(Talk talk, Turn window)
    {
        if (Text(window.Output, "window", "suggestedStart") is null)
            return Stuck(talk);

        var best = Suppliers(window)
            .Where(supplier => supplier is { Refused: false, AskedBefore: false } && !talk.CouldNotHave(supplier.Id))
            .OrderByDescending(supplier => supplier.Preferred)
            .ThenByDescending(supplier => supplier.Free)
            .ThenByDescending(supplier => supplier.Price is not { } price || price <= talk.MaxAmount)
            .ThenBy(supplier => supplier.ChargesCard)
            .FirstOrDefault();
        if (best is null)
            return Stuck(talk);

        var open = Find(talk.Latest("cleaning.status")?.Output, "request") is { ValueKind: JsonValueKind.Object };
        return Call(open ? SupplierReplaceTool.Name : SupplierRequestTool.Name, new { talk.BookingId, supplierId = best.Id });
    }

    private sealed record Supplier(Guid Id, bool Preferred, bool Free, bool Refused, bool AskedBefore, bool ChargesCard, decimal? Price);

    private static List<Supplier> Suppliers(Turn window) =>
    [
        .. Find(window.Output, "suppliers")!.Value.EnumerateArray().Select(row => new Supplier(
            row.GetProperty("supplierId").GetGuid(), Flag(row, "preferred"), Flag(row, "free"), Flag(row, "refused"), Flag(row, "askedBefore"), Flag(row, "chargesCard"), Number(row, "price"))),
    ];

    // The price to answer: the one just offered, or the one the supplier wrote when it took the job.
    private static decimal? Offered(Turn turn) =>
        Find(turn.Output, "request", "offer") is { ValueKind: JsonValueKind.Object } offer ? Number(offer, "amount")
        : Flag(turn.Output, "request", "priceToAgree") ? Number(turn.Output, "request", "price")
        : null;

    private static JsonElement? Find(JsonElement? from, params string[] path)
    {
        foreach (var name in path)
        {
            if (from is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty(name, out var next))
                return null;
            from = next;
        }

        return from;
    }

    private static string? Text(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static bool Flag(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.True };

    private static decimal? Number(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.Number } number ? number.GetDecimal() : null;

    private sealed record Turn(string Tool, JsonElement Input, bool Ok, string Reason, JsonElement? Output);

    private sealed record Talk(Guid BookingId, decimal? MaxAmount, bool PersonAnswered, IReadOnlyList<Turn> Turns, bool CalledBack, bool WasCalledBack)
    {
        public Turn? Last => Turns.Count == 0 ? null : Turns[^1];

        public static Talk Of(IReadOnlyList<AgentModelMessage> messages)
        {
            var mandate = JsonDocument.Parse(messages[0].Content[messages[0].Content.IndexOf('{', StringComparison.Ordinal)..]).RootElement;
            var turns = new List<Turn>();
            for (var i = 1; i + 1 < messages.Count; i++)
            {
                if (messages[i].Role != AgentModelRole.Assistant)
                    continue;

                var result = JsonDocument.Parse(messages[i + 1].Content).RootElement;
                turns.Add(new Turn(
                    messages[i].ToolName!, JsonDocument.Parse(messages[i].ToolArguments!).RootElement, Text(result, "outcome") == "ok", Text(result, "reason") ?? string.Empty, Find(result, "output")));
            }

            return new Talk(
                Guid.Parse(Text(mandate, "case", "bookingId")!), Number(mandate, "limits", "maxAmount"), Find(mandate, "alreadyAnsweredByPerson") is { ValueKind: JsonValueKind.Array }, turns,
                messages.Count > 1 && messages[^1] is { Role: AgentModelRole.User } note && !note.Content.StartsWith("Your last answer", StringComparison.Ordinal),
                messages.Skip(1).Any(message => message.Role == AgentModelRole.User));
        }

        public bool Tried(string tool) => Turns.Any(turn => turn.Tool == tool);

        public Turn? Latest(string tool) => Turns.LastOrDefault(turn => turn.Tool == tool);

        public Turn? SinceStatus(string tool) => Turns.Reverse().TakeWhile(turn => turn.Tool != "cleaning.status").FirstOrDefault(turn => turn.Tool == tool);

        public bool PersonRefused(decimal? amount) =>
            Turns.Any(turn => turn is { Tool: SupplierAcceptOfferTool.Name, Reason: AgentReasons.ConfirmRejected or AgentReasons.LimitedByPerson } && Number(turn.Input, "amount") <= amount);

        public bool CouldNotHave(Guid supplierId) =>
            Turns.Any(turn => turn is { Tool: SupplierRequestTool.Name or SupplierReplaceTool.Name, Ok: false } && turn.Reason != CleaningToolCodes.OutsideWindow
                              && turn.Reason != CleaningToolCodes.AnotherHasIt && Text(turn.Input, "supplierId") == supplierId.ToString());
    }
}
