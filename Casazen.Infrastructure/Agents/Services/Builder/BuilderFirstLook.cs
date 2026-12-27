using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Evaluations;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What is done with a question that came before anybody opened the function it is about.</summary>
internal enum FirstQuestion
{
    /// <summary>Without the answer there is nothing to look at.</summary>
    Ask,

    /// <summary>The function is known: who calls it sees which value is missing, and shows what changes before the yes.</summary>
    LookAtTheFunction,

    /// <summary>CasaZen knows requests like this one, or has no function for it: it is read again to be decided.</summary>
    Decide,
}

/// <summary>
/// Who understands a request sees what the functions are for and not what they need. Most of what it asks is already written, is shown before the yes, or is about something that
/// cannot be done: a list of the sentences that ask for nothing never ends, so what decides is what CasaZen has for the job.
/// </summary>
internal static class BuilderFirstLook
{
    public static FirstQuestion At(BuilderContext context, Understanding said, SaidQuestion asked)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(said);
        ArgumentNullException.ThrowIfNull(asked);

        var card = context.Near.Cards(context.Said).FirstOrDefault();
        if (!context.Abilities.HasSkill || card?.Outcome == AgentRequestOutcomes.Asking || !IsOfNow(context, said))
            return FirstQuestion.Ask;

        var functions = said.Functions.Select(name => context.Abilities.Find(BuilderPlanRepair.Known(name, context.Abilities.Vocabulary.Tools))).OfType<AgentToolDescriptor>().ToList();
        if (functions.Count > 0)
            return functions.Exists(tool => Needs(tool, asked)) ? FirstQuestion.Ask : FirstQuestion.LookAtTheFunction;

        // It says what they want and no function for it: what is missing is the function, and an answer would not bring it.
        var isClear = said.Intent == Understanding.Action && !string.IsNullOrWhiteSpace(said.Wish);
        return card is not null || isClear ? FirstQuestion.Decide : FirstQuestion.Ask;
    }

    // A draft has its own rule, and the change of a flow that is there is a draft too.
    private static bool IsOfNow(BuilderContext context, Understanding said) =>
        said.Intent is Understanding.Action or Understanding.Unclear || (said.Intent == Understanding.Change && !said.Flows.Any(flow => context.Refs.Flow(flow) is not null));

    // «Per quale casa?», of a function that is called on one house: the real ones are shown at once, and nothing would be found by looking.
    private static bool Needs(AgentToolDescriptor tool, SaidQuestion asked) =>
        Enum.TryParse<AgentRequestNameKind>(asked.Kind, ignoreCase: true, out var kind) && kind switch
        {
            AgentRequestNameKind.House => BuilderNeeds.Requires(tool, "propertyId", "propertyIds"),
            AgentRequestNameKind.Booking => BuilderNeeds.Requires(tool, "bookingId"),
            AgentRequestNameKind.Guest => BuilderNeeds.Requires(tool, "guestId"),
            AgentRequestNameKind.Supplier => BuilderNeeds.Requires(tool, "supplierId"),
            AgentRequestNameKind.Owner => BuilderNeeds.Requires(tool, "ownerId"),
            _ => false,
        };
}
