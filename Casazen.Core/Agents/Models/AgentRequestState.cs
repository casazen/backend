using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Routines.Models;

namespace Casazen.Core.Agents.Models;

/// <summary>What a request already said and still has to ask, as it is kept between one answer and the next.</summary>
public sealed record AgentRequestState
{
    public IReadOnlyList<AgentRequestMessage> Messages { get; init; } = [];

    public AgentRequestPlace Place { get; init; } = new();

    /// <summary>The houses and the people the conversation speaks of, already found among the real ones.</summary>
    public IReadOnlyList<AgentRequestName> Names { get; init; } = [];

    public IReadOnlyList<AgentRequestFile> Files { get; init; } = [];

    /// <summary>How many questions were asked to understand. The ones about a choice or a yes do not count.</summary>
    public int Asked { get; init; }

    /// <summary>How many were asked for data a function said it still needs: the person is giving them one at a time, and stopping halfway would waste every answer.</summary>
    public int AskedForData { get; init; }

    public AgentRequestQuestion? Question { get; init; }

    public AgentRequestProposal? Proposal { get; init; }

    public AgentRequestMatch? Match { get; init; }

    public AgentRequestGap? Gap { get; init; }

    public AgentTrial? Trial { get; init; }

    public AgentRequestResult? Result { get; init; }

    /// <summary>The choice that ended the request: the same one sent again, because its answer was lost, is not an error.</summary>
    public AgentRequestChoice? EndedBy { get; init; }

    /// <summary>How the draft came to be what it is. <c>null</c> while the Builder does not learn.</summary>
    public AgentRequestLearning? Learning { get; init; }

    public AgentRequestAction? Action { get; init; }

    /// <summary>How many writes the conversation already asked: each one has a key of its own.</summary>
    public int Actions { get; init; }

    /// <summary>What the functions of CasaZen answered while the job was being done, to go on from there after a question.</summary>
    public IReadOnlyList<AgentTurn> Turns { get; init; } = [];

    /// <summary>The page of what a function read last: when it cannot be told in words, the person finds it there.</summary>
    public string? SeenAt { get; init; }

    /// <summary>The functions the job was found to need: after a question they are given again, without asking the AI for them a second time.</summary>
    public IReadOnlyList<string> Functions { get; init; } = [];

    /// <summary>One call of one function is all of the job: when it is done there is nothing left to ask the AI.</summary>
    public bool IsOneCall { get; init; }

    /// <summary>The function whose values the person is giving one at a time, from the first question to the end of the job.</summary>
    public AgentRequestForm? Form { get; init; }

    /// <summary>What each function answered last is what counts: a list that was completed is not missing any more.</summary>
    private bool LacksData => Form is { Need: not null } || Turns.GroupBy(turn => turn.Tool).Any(answers => SaysWhatIsMissing(answers.Last().Result));

    public bool MayAsk(int questions, int dataQuestions) => LacksData ? AskedForData < dataQuestions : Asked < questions;

    public AgentRequestState CountingAQuestion() => LacksData ? this with { AskedForData = AskedForData + 1 } : this with { Asked = Asked + 1 };

    /// <summary>Every question is a new one, also with the same words: an answer to the one before it must not end up here.</summary>
    public AgentRequestState Asking(AgentRequestQuestion question) => this with { Question = question with { Id = Guid.NewGuid().ToString("N") } };

    public static AgentRequestState StartingFrom(string text) => new() { Messages = [new AgentRequestMessage(AgentRequestMessage.You, text)] };

    public static AgentRequestState FromStored(string json) => AgentJson.Read<AgentRequestState>(json) ?? new();

    public string ToJson() => AgentJson.Serialize(this);

    public AgentRequestState Said(string from, string text) => Said(new AgentRequestMessage(from, text));

    public AgentRequestState Said(AgentRequestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return string.IsNullOrWhiteSpace(message.Text) ? this : this with { Messages = [.. Messages, message] };
    }

    /// <summary>The same conversation with nothing open: what comes next is decided again. The draft stays, because the next words may be about it.</summary>
    public AgentRequestState Reopened() => this with { Question = null, Match = null, Gap = null, Trial = null, Result = null, Action = null, Form = null };

    private static bool SaysWhatIsMissing(JsonElement result) =>
        result is { ValueKind: JsonValueKind.Object } && result.TryGetProperty("output", out var output) && output is { ValueKind: JsonValueKind.Object } && output.TryGetProperty("missing", out var missing)
        && missing.ValueKind switch
        {
            JsonValueKind.Array => missing.GetArrayLength() > 0,
            JsonValueKind.String => missing.GetString()!.Length > 0,
            _ => false,
        };
}

public sealed record AgentRequestMessage(string From, string Text)
{
    public const string You = "you";

    public const string Casazen = "casazen";

    /// <summary>The code read it, or wrote it, and it has a contact inside: the AI has nothing to do with it, not even with what stands for it.</summary>
    public bool IsNotForTheAi { get; init; }
}

/// <param name="Input">What was given until now, with the real values.</param>
/// <param name="Need">What the person is being asked, or <c>null</c> when nothing is missing any more.</param>
public sealed record AgentRequestForm(string Tool, JsonElement Input, AgentToolNeed? Need);

/// <summary>Where the person was when the request started. <paramref name="Separate"/>: they said they want a flow of its own, not a change of the one that is there.</summary>
public sealed record AgentRequestPlace(string? Intent = null, Guid? PropertyId = null, Guid? BookingId = null, Guid? FlowId = null, bool Separate = false);

public static class AgentRequestIntents
{
    public const string Edit = "edit";

    public const string AddStep = "addStep";

    public const string AddAgent = "addAgent";

    public const string AskAuthor = "askAuthor";

    public static IReadOnlyList<string> All { get; } = [Edit, AddStep, AddAgent, AskAuthor];
}

/// <summary><paramref name="Id"/> is <c>null</c> for somebody CasaZen does not know: a new guest, for example.</summary>
public sealed record AgentRequestName(AgentRequestNameKind Kind, string Words, string? Id, string Label);

public enum AgentRequestNameKind
{
    House,
    Supplier,
    Colleague,
    Guest,
    Owner,
    Booking,
}

/// <summary>What was read in a file. The file itself is not kept.</summary>
public sealed record AgentRequestFile(string Name, JsonElement Content);

public sealed record AgentRequestQuestion(string Text, AgentRequestQuestionKind Kind, AgentRequestQuestionPurpose Purpose)
{
    /// <summary>The question kept before each one had an identifier: it is the only one of its request.</summary>
    private const string FirstId = "0";

    public string Id { get; init; } = FirstId;

    public IReadOnlyList<AgentRequestOption> Options { get; init; } = [];

    public bool AllowText { get; init; }

    /// <summary>What the answer is about, when it is somebody or something to find among the real ones.</summary>
    public AgentRequestName? About { get; init; }

    /// <summary>The functions the job was understood to need when the question was asked. <c>null</c> when nothing is learned from the answer.</summary>
    public IReadOnlyList<string>? Topics { get; init; }

    /// <summary>The sentence to remember, for <see cref="AgentRequestQuestionPurpose.Memory"/>.</summary>
    public string? Memory { get; init; }
}

public sealed record AgentRequestOption(string Key, string Label, string? Detail = null);

public enum AgentRequestQuestionKind
{
    Choice,
    Text,
    Amount,
    Date,
    Property,
    Person,
    File,
}

public enum AgentRequestQuestionPurpose
{
    /// <summary>Something is missing in what the person said.</summary>
    Detail,

    /// <summary>A function said it still needs this value: the answer goes into <see cref="AgentRequestState.Form"/>.</summary>
    Data,

    /// <summary>A house or a person has to be chosen among the real ones.</summary>
    Name,

    /// <summary>Two flows would do the same job on the same case.</summary>
    Conflict,

    /// <summary>The yes to one write.</summary>
    Confirm,

    /// <summary>What a memory is about.</summary>
    Memory,

    /// <summary>The AI did not answer: nothing is lost, it can be tried again.</summary>
    Retry,

    /// <summary>Somebody else asked the owner of a flow to change it: the owner says whether to go on.</summary>
    AskedByColleague,
}

/// <summary>A flow that is ready to be tried. Nothing of it is saved until the person switches it on, but for the routines it needs, which stay off.</summary>
public sealed record AgentRequestProposal(string Name, AgentFlowDefinition Definition)
{
    /// <summary>What it does, in one sentence.</summary>
    public string Words { get; init; } = string.Empty;

    public IReadOnlyList<AgentScriptDraft> Scripts { get; init; } = [];

    public IReadOnlyList<AgentRoutineDraft> Routines { get; init; } = [];

    /// <summary>Why a step needs an agent and nothing simpler, by the key of the step.</summary>
    public IReadOnlyDictionary<string, string> Why { get; init; } = new Dictionary<string, string>();

    /// <summary><c>null</c> for every house.</summary>
    public IReadOnlyList<Guid>? PropertyIds { get; init; }

    /// <summary>The person asked for other houses: without it the flow that is changed keeps its own.</summary>
    public bool ChangesHouses { get; init; }

    /// <summary>The flow that changes, with the version the change was made on.</summary>
    public Guid? FlowId { get; init; }

    public int? BaseVersion { get; init; }

    /// <summary>The names of <see cref="PropertyIds"/> when the draft was written, for who reads it.</summary>
    public IReadOnlyList<string> Houses { get; init; } = [];

    /// <summary>The flow that stops when this one starts: the person chose this one.</summary>
    public Guid? PausesFlowId { get; init; }

    public string? PausesFlowName { get; init; }

    /// <summary>The names of the routines that from now on start only inside the flow.</summary>
    public IReadOnlyList<string> LinkedRoutines { get; init; } = [];
}

/// <summary>A routine the flow needs and that does not exist yet. <paramref name="RoutineId"/> is there from the trial on: it was created, switched off.</summary>
public sealed record AgentRoutineDraft(string StepKey, ProposedRoutine Routine, Guid? RoutineId = null)
{
    public IReadOnlyList<Guid> TemplateIds { get; init; } = [];

    /// <summary>The routine that becomes this one when the person says yes: a flow that is only a routine changes with it.</summary>
    public Guid? Replaces { get; init; }
}

/// <summary>An empty <paramref name="After"/> says that the flow already does what was asked.</summary>
public sealed record AgentRequestMatch(Guid FlowId, string Name, string Before, string After);

public sealed record AgentRequestGap(string Title, string Detail, string? Alternative)
{
    /// <summary>The flow belongs to somebody else: choosing the alternative asks them to change it.</summary>
    public Guid? OwnersFlowId { get; init; }

    /// <summary>The name of the function CasaZen would need, as <c>area.verb</c>.</summary>
    public string? Missing { get; init; }
}

public sealed record AgentRequestResult(AgentRequestResultKind Kind, string Label, Guid? FlowId = null, string? Url = null);

public enum AgentRequestResultKind
{
    Flow,
    Action,
    Navigation,
}

/// <summary>
/// The write the person is asked about. The yes is written here by the service that received it, and it is worth for this tool, this input and what the question said.
/// </summary>
public sealed record AgentRequestAction(string Tool, JsonElement Input, string InputHash, string Key, decimal? Amount, string? Currency, DateTime? ApprovedAt = null)
{
    /// <summary>The input as the AI wrote it, with a reference in the place of every contact: it is the only one the AI reads again.</summary>
    public JsonElement? Written { get; init; }

    public string? Code { get; init; }

    public IReadOnlyDictionary<string, string>? Facts { get; init; }

    /// <summary>The same write, waiting for a yes to the question as it is now.</summary>
    public AgentRequestAction Asking(AgentConfirmationRequest? question) =>
        this with { Amount = question?.Amount, Currency = question?.Currency, Code = question?.Code, Facts = question?.Facts, ApprovedAt = null };

    private const string KeyPrefix = "request:";

    public static string KeyOf(Guid requestId, int number) => string.Create(CultureInfo.InvariantCulture, $"{KeyPrefix}{requestId:N}:{number}");

    /// <summary>The request a key belongs to, or <c>null</c> for the key of a run.</summary>
    public static Guid? RequestOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.StartsWith(KeyPrefix, StringComparison.Ordinal) && key.Length > KeyPrefix.Length + 32 && Guid.TryParseExact(key.AsSpan(KeyPrefix.Length, 32), "N", out var id) ? id : null;
    }
}
