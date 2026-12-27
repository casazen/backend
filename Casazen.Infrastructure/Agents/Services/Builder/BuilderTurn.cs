using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Where the conversation is after an answer.</summary>
internal sealed record BuilderTurn(AgentRequestState State, AgentRequestStatus Status)
{
    public static BuilderTurn Ask(AgentRequestState state, AgentRequestQuestion question) =>
        new(state.Asking(question), question.Purpose == AgentRequestQuestionPurpose.Conflict ? AgentRequestStatus.Conflict : AgentRequestStatus.Asking);

    /// <summary>A question the person answers with their own words.</summary>
    public static BuilderTurn AskAgain(AgentRequestState state, string text) =>
        Ask(state, new AgentRequestQuestion(text, AgentRequestQuestionKind.Text, AgentRequestQuestionPurpose.Detail) { AllowText = true });

    public static BuilderTurn Stop(AgentRequestState state, AgentRequestGap gap) => new(state with { Gap = gap, Proposal = null }, AgentRequestStatus.NotPossible);

    /// <summary>The job is over: the page it looked at and the functions it used are not those of the next one.</summary>
    public static BuilderTurn Finish(AgentRequestState state, AgentRequestResult? result) =>
        new(state with { Result = result, Proposal = null, Turns = [], Action = null, Form = null, SeenAt = null, Functions = [], IsOneCall = false }, AgentRequestStatus.Done);

    /// <summary>The AI did not answer. What was said is kept, and the two reasons are told apart: one is solved by waiting, the other by adding credits.</summary>
    public static BuilderTurn TryLater(AgentRequestState state, BuilderFailure failure) => Ask(
        state,
        new AgentRequestQuestion(
            AgentBuilderTexts.Of(failure switch { BuilderFailure.OutOfCredit => "RetryOutOfCredit", BuilderFailure.Unavailable => "RetryUnavailable", _ => "RetryUnusable" }),
            AgentRequestQuestionKind.Choice,
            AgentRequestQuestionPurpose.Retry)
        {
            Options = [new AgentRequestOption(BuilderKeys.Retry, AgentBuilderTexts.Of("OptionRetry"))],
        });
}

internal static class BuilderKeys
{
    public const string Yes = "yes";

    public const string No = "no";

    public const string Keep = "keep";

    public const string New = "new";

    public const string Retry = "retry";
}
