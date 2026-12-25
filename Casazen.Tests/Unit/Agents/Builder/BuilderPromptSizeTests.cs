using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>How long the instructions are with every function of CasaZen switched on, for every request of <see cref="AgentRequestExamples"/>.</summary>
public class BuilderPromptSizeTests(ITestOutputHelper output)
{
    private const int MostSection = 2_000;

    private static readonly string LongestRequest = string.Join(' ', Enumerable.Repeat("Dopo ogni partenza trova chi pulisce, avvisa gli ospiti e prepara il pagamento.", 6));

    public static IEnumerable<object[]> Requests => AgentRequestExamples.All.SelectMany(example => new[] { new object[] { example.Id, false }, [example.Id, true] });

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task Instructions_WithEveryFunctionOn_StayUnderTheirCeiling(string id, bool withSkill)
    {
        var example = AgentRequestExamples.Find(id);
        var context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(example.Text), withSkill ? BuilderWholeCatalog.Skilled : null);
        var said = new Understanding { Intent = Understanding.Automation, Wish = example.Text, Functions = example.Needs is { } needed ? [needed] : [] };

        var understanding = await SizeAsync("understand", context, BuilderSchemas.Understanding, BuilderPrompts.Understand(context, mayAsk: true));
        var composing = await SizeAsync("compose", context, BuilderSchemas.Plan, BuilderPrompts.Compose(context, BuilderFocus.Of(context, said, [], null), mayAsk: true, hasFlows: true));

        Assert.True(understanding < BuilderBill.MostToUnderstand, $"understand: {understanding}");
        Assert.True(composing < BuilderBill.MostToCompose, $"compose: {composing}");
    }

    [Fact]
    public async Task Instructions_OfALongRequestAboutManyThings_StayUnderTheirCeiling()
    {
        var context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(LongestRequest));
        var said = new Understanding { Intent = Understanding.Automation, Wish = LongestRequest, Functions = [.. BuilderWholeCatalog.Tools.OrderByDescending(tool => tool.InputSchema.Length).Take(5).Select(tool => tool.Name)], Routine = true };

        Assert.True(await SizeAsync("understand", context, BuilderSchemas.Understanding, BuilderPrompts.Understand(context, mayAsk: true)) < BuilderBill.MostToUnderstand);
        // The person asks for five things and all of them are described: only the whole has a ceiling.
        Assert.True(await SizeAsync("compose", context, BuilderSchemas.Plan, BuilderPrompts.Compose(context, BuilderFocus.Of(context, said, [], null), mayAsk: true, hasFlows: true), BuilderBill.MostToCompose) < BuilderBill.MostToCompose);
    }

    [Theory]
    [InlineData("Crea una prenotazione per Luca La Rocca", BookingsQuoteTool.Name, BookingsCreateTool.Name)]
    [InlineData("Quante case si liberano domani?", "calendar.availability")]
    [InlineData("Come si collega un calendario?")]
    public async Task Work_DoneNow_StaysUnderItsCeiling(string text, params string[] functions)
    {
        var size = await ActingAsync(AgentRequestState.StartingFrom(text) with { Functions = functions });

        Assert.True(size < BuilderBill.MostToAct, $"act: {size}");
    }

    /// <summary>With the whole catalogue: understanding, the call of the function and one answer no rule can read, while seven values are being asked by the code.</summary>
    [Fact]
    public async Task Booking_FromTheNameAlone_StaysUnderItsCeiling_AlsoWithAFreeAnswer()
    {
        const string Text = "Crea una prenotazione per Luca La Rocca";
        var state = AgentRequestState.StartingFrom(Text) with { Functions = [BookingsCreateTool.Name] };
        var context = BuilderWholeCatalog.Context(state);
        var given = AgentJson.ToElement(new { guestFirstName = "Luca", guestLastName = "La Rocca", propertyId = Guid.NewGuid(), checkIn = "2027-01-10", checkOut = "2027-01-12", adults = 2, channel = "direct", priceKind = "agreed" });
        var missing = AgentJson.ToElement(new { outcome = "rejected", reason = "booking.data_missing", output = new { missing = new[] { "price", "email" }, next = "price" } });
        var open = state.Said(AgentRequestMessage.You, "un po' meno, togli le pulizie") with
        {
            Form = new AgentRequestForm(BookingsCreateTool.Name, given, new AgentToolNeed(AgentToolNeedKind.Amount, "total", "Dal 10/01/2027 al 12/01/2027 il totale calcolato è 250 €. Va bene o avete deciso un altro prezzo?")),
            Turns = [new AgentTurn("call_1", BookingsCreateTool.Name, given, missing)],
        };

        var understanding = await SizeAsync("understand", context, BuilderSchemas.Understanding, BuilderPrompts.Understand(context, mayAsk: true));
        var acting = await ActingAsync(state);
        var again = await ActingAsync(open);

        Assert.True(understanding + acting < BuilderBill.MostForABooking, $"booking: {understanding} + {acting}");
        Assert.True(understanding + acting + again < BuilderBill.MostForABooking + BuilderBill.MostToAct, $"booking with a free answer: {understanding} + {acting} + {again}");
        Assert.True(again < BuilderBill.MostToAct, $"free answer: {again}");
    }

    /// <summary>What a provider keeps of the last request is its beginning: whatever changes from a request to the next one comes after what never does.</summary>
    [Fact]
    public void Instructions_BeginWithWhatIsTheSameForEverybody()
    {
        var one = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom("Quando partono chiedi una recensione"));
        var other = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom("Ogni venerdì ordina la biancheria"));

        var understanding = SharedStart(BuilderPrompts.Understand(one, mayAsk: true), BuilderPrompts.Understand(other, mayAsk: true));
        var composing = SharedStart(
            BuilderPrompts.Compose(one, BuilderFocus.Of(one, new Understanding(), [], null), mayAsk: true, hasFlows: false),
            BuilderPrompts.Compose(other, BuilderFocus.Of(other, new Understanding(), [], null), mayAsk: true, hasFlows: false));

        output.WriteLine($"understand: {understanding}, compose: {composing}");
        Assert.True(understanding > 1_024 && composing > 1_024, $"{understanding} {composing}");
    }

    private async Task<long> ActingAsync(AgentRequestState state)
    {
        var context = BuilderWholeCatalog.Context(state);
        var needed = BuilderActions.Needed(state);
        var given = BuilderActions.Given(context, needed, context.Near.Functions(context.Said));
        var size = await BuilderBill.InputAsync(new AgentModelRequest(
            context.OrgId, BuilderPrompts.Act(context, given, needed, context.Said, mayAsk: true), BuilderActions.Messages(context, state, null), given, BuilderSchemas.Action.Schema, BuilderSchemas.Action.Tier, 1_000, AgentTokenPurposes.Agents)
        { ResponseOutline = BuilderSchemas.Action.Outline });

        output.WriteLine($"act: {size}, with {string.Join(", ", given.Select(tool => tool.Name))}");
        return size;
    }

    private async Task<long> SizeAsync(string stage, BuilderContext context, BuilderShape shape, string system, int mostSection = MostSection)
    {
        var size = await BuilderBill.InstructionsAsync(new AgentModelRequest(
            context.OrgId, system, [new AgentModelMessage(AgentModelRole.User, "{}")], [], shape.Schema, shape.Tier, 1_000, AgentTokenPurposes.Agents)
        { ResponseOutline = shape.Outline });
        output.WriteLine($"{stage}: {size}");
        foreach (var section in system.Split("\n## "))
        {
            var (title, tokens) = (section.Split('\n')[0], AiTokenEstimator.Estimate(section));
            output.WriteLine($"  {title[..Math.Min(40, title.Length)]}: {tokens}");
            Assert.True(tokens < mostSection, $"{stage}, {title}: {tokens}");
        }

        return size;
    }

    private static long SharedStart(string one, string other) => AiTokenEstimator.Estimate(one[..one.Zip(other).TakeWhile(pair => pair.First == pair.Second).Count()]);
}
