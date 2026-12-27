using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services.Builder;

internal static partial class BuilderPrompts
{
    private const string ActRules =
        """


        Do now, once, what the person asks, with the functions you are given. Read what you need before you change anything. For a write give all the values the person gave: CasaZen shows them and asks for the yes, so do not ask for it yourself.
        Give the functions the id of the people, the houses and the bookings in "known". email_1 and phone_1 are contacts the person wrote: pass them as they are. A value you see as [email], [tel] or [documento] is hidden: it is there, do not ask for it and do not pass it.
        Never invent a value: what is missing and has no obvious default is one question.
        A function that answers with "missing" does not want you to ask: call it with what you have, and CasaZen asks the person for the rest, one thing at a time.
        About how CasaZen works say only what a function answered, never what you believe: when it answers nothing, say that you do not know.
        When you use no function, answer with the final object:
        - status "done": the answer, or what was done, in one to three sentences.
        - status "page": the job is easier, or only possible, on one of the pages: give page and say in text what the person finds there.
        - status "need": the job needs one of the other functions, of which you only see the name: put their whole names in functions and nothing else, CasaZen gives them to you.
        - status "cannot": no function and no page can do it: fill lacking, and in function the name the missing function would have, like "area.verb".
        """;

    private const string ActQuestion = "\n- status \"ask\": one single thing is missing. Fill question, one short sentence; when the answer is a house, a supplier, a colleague, a guest, an owner or a booking use that kind and no options.";

    private const string ActNoQuestion = "\nYou already asked enough: do not use the status \"ask\".";

    // The guest first: what the person says of a new booking is almost always who it is for.
    private const string ANewBooking =
        """
        Call bookings.create at once with only what the person said, even if it is just a name: the known guest as "guestId", a new one as "guestFirstName" and "guestLastName". CasaZen asks for the rest, proposes other nights or houses when it is not free, says the price and asks for the yes.
        bookings.quote is only for who wants to know a price or a free period. Leave out the channel, the days, the people and the price nobody said. A total the person said is "total" with "priceKind" "agreed".
        The e-mail and the phone number the person wrote are references: give them in "guestEmail" and "guestPhone", also where the function says to leave them out.
        """;

    private static string AFormOpen(string tool) =>
        $"""
        CasaZen is asking the person for the values {tool} needs. "asked" is its last question, the last message is what they answered, and the last call shows what was already given.
        Call {tool} again with all of that and with what the person adds or changes now. A contact you do not see is there: leave it out.
        When they give up, use the status "done" and say that nothing was done. When they want something else, or something more, use the status "other" and nothing else.
        """;

    /// <param name="given">The functions the call comes with: the others are only named.</param>
    /// <param name="needed">The ones this job already used or needs: only the instructions of these are worth their length.</param>
    public static string Act(BuilderContext context, IReadOnlyList<AgentToolDescriptor> given, IReadOnlyList<string> needed, string words, bool mayAsk)
    {
        var text = new StringBuilder(Who).Append(ActRules).Append(mayAsk ? ActQuestion : ActNoQuestion);
        if (needed.Any(name => name is BookingsQuoteTool.Name or BookingsCreateTool.Name) && context.Abilities.Find(BookingsCreateTool.Name) is not null)
            text.Section("A new booking").Append(ANewBooking);
        if (context.State.Form is { } form)
            text.Section("Where the job is").Append(AFormOpen(form.Tool));
        var others = context.Abilities.Tools.Except(given).Select(tool => tool.Name).ToList();
        if (others.Count > 0)
            text.Section("Other functions, by area").Append(ByArea(others));
        return text.Pages(context, words).ToString();
    }
}
