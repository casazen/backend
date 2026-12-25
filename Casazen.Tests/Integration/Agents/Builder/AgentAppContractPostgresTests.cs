using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>What the app sends and what it reads, with the names written as the app writes them: one that changes on this side only has to stop here and not on the screen of a person.</summary>
public class AgentAppContractPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["request"] = "id,status,messages,question,proposal,match,gap,test,result",
        ["messages"] = "from,text",
        ["question"] = "id,text,kind,options,allowText",
        ["options"] = "key,label,detail",
        ["proposal"] = "name,goal,steps,facts,definition",
        ["steps"] = "kind,title,detail",
        ["facts"] = "label,value",
        ["match"] = "flowId,name,before,after",
        ["gap"] = "title,detail,alternative",
        ["test"] = "cases,summary",
        ["cases"] = "label,outcome,detail",
        ["summary"] = "ok,ask,fail",
        ["result"] = "kind,flowId,url,label",
        ["notice"] = "id,flowId,flowName,text,items,fromVersion,toVersion,status,createdAt,previousOwner",
        ["items"] = "title,detail",
        ["previousOwner"] = "id,name",
    };

    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal)
    {
        ["request.status"] = "asking,proposal,match,conflict,notPossible,testing,ready,done",
        ["messages.from"] = "you,casazen",
        ["question.kind"] = "choice,text,amount,date,property,person,file",
        ["steps.kind"] = "routine,script,webhook,agent,check,confirm,builtin,browser",
        ["cases.outcome"] = "ok,ask,fail",
        ["result.kind"] = "flow,action,navigation",
    };

    [PostgresFact]
    public async Task Conversation_FromTheFirstWordToTheSwitch_IsTheOneTheAppKnows()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks([
            Understood("automation", "Ogni venerdì ordinare la biancheria", question: Ask("A che ora?", "choice", "Alle 9", "Alle 18")),
            .. BuilderRequests.All.Single(item => item.Id == "raccontata-13").Model(world, Now),
        ]);

        var asked = await SendAsync(client, Url, """{"text":"Ogni venerdì ordina la biancheria"}""");
        var proposal = await SendAsync(client, $"{Url}/{IdOf(asked)}/answers", $$"""{"answer":"{{KeyOf(asked, "Alle 9")}}","questionId":"{{QuestionOf(asked)}}"}""");
        var resumed = Known(await ReadAsync(await client.GetAsync($"{Url}/{IdOf(asked)}")));
        var tried = await SendAsync(client, $"{Url}/{IdOf(asked)}/confirm", """{"choice":"create"}""");
        var done = await SendAsync(client, $"{Url}/{IdOf(asked)}/confirm", """{"choice":"create","autonomy":"withinLimits"}""");

        Assert.Equal(["asking", "proposal", "ready", "done"], new[] { asked, proposal, tried, done }.Select(StatusOf));
        Assert.Equal(proposal.GetRawText(), resumed.GetRawText());
        Assert.Equal(JsonValueKind.Object, tried.GetProperty("test").ValueKind);
        var made = (await FlowsAsync(world.OrgId)).Single(flow => flow.Id != world.Cleaning);
        Assert.Equal((made.Id, AgentAutonomy.WithinLimits), (done.GetProperty("result").GetProperty("flowId").GetGuid(), made.Autonomy));
    }

    [PostgresFact]
    public async Task Answers_ThatEndTheConversationEarly_AreTheOnesTheAppKnows()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(
            Understood("automation", "Dopo ogni partenza trovare chi pulisce", flows: ["flow_1"], starts: ["checkoutOccurred"], functions: ["supplier.request"]), Covered("flow_1", "Trova chi pulisce."),
            Understood("unsupported", "Cucinare per gli ospiti", lacking: Lack("CasaZen non cucina per gli ospiti.", "Ti ricordo io di ordinare la cena")),
            Understood("page", "Vedere i prezzi", page: Page("house_prices")));

        var match = await SendAsync(client, Url, """{"text":"Dopo ogni partenza trova qualcuno che pulisca"}""");
        var gap = await SendAsync(client, Url, """{"text":"Cucina per gli ospiti"}""");
        var page = await SendAsync(client, Url, $$$"""{"text":"Fammi vedere i prezzi","context":{"propertyId":"{{{world.Navigli.Id}}}"}}""");

        Assert.Equal(["match", "notPossible", "done"], new[] { match, gap, page }.Select(StatusOf));

        // Nothing written in «after» is how the app knows that the flow already does the job.
        Assert.Equal((world.Cleaning, string.Empty), (match.GetProperty("match").GetProperty("flowId").GetGuid(), match.GetProperty("match").GetProperty("after").GetString()));
        Assert.Equal("Ti ricordo io di ordinare la cena", gap.GetProperty("gap").GetProperty("alternative").GetString());
        Assert.Equal($"/app/short-rent/properties/{world.Navigli.Id}/pricing", page.GetProperty("result").GetProperty("url").GetString());
    }

    [PostgresTheory]
    [InlineData("edit", null)]
    [InlineData("addStep", "They want one more step.")]
    [InlineData("addAgent", "They want an agent to work after what is there.")]
    public async Task OpenedFlow_WithWhatThePageKnows_IsTheOneThatChanges(string intent, string? told)
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", "Dopo il controllo chiedere conferma"),
            Flow("Pulizie", "Come adesso, e alla fine ti chiede un ok.", [Keep("pulizie"), Keep("controllo"), Confirm("ok", "Va bene così?", ["controllo"])], relation: "change", flow: "flow_1", before: "Finisce da solo.", after: "Alla fine ti chiede un ok."));

        var proposal = await SendAsync(
            Client(world.OwnerId), Url,
            $$$"""{"text":"Alla fine chiedimi un ok","flowId":"{{{world.Cleaning}}}","context":{"propertyId":"{{{world.Trastevere.Id}}}","bookingId":"{{{world.Booking.Id}}}","intent":"{{{intent}}}"}}""");

        Assert.Equal("proposal", StatusOf(proposal));
        Assert.Equal(["agent", "check", "confirm"], KindsOf(proposal));
        Assert.All(new[] { "house_1", "booking_1" }, known => Assert.Contains(known, script.Requests[0].Messages[0].Content));
        string[] expected = told is null ? [] : [told];
        Assert.Equal(expected, new[] { "They want one more step.", "They want an agent to work after what is there." }.Where(script.Requests[1].System.Contains));
    }

    [PostgresFact]
    public async Task OpenedFlow_OfAColleague_WithTheAskOfTheApp_ReachesWhoHasIt()
    {
        var world = await WorldAsync();
        var member = await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var script = Thinks();

        var sent = await SendAsync(Client(member), Url, $$$"""{"text":"La domenica usa Marco Riva","flowId":"{{{world.Cleaning}}}","context":{"intent":"askAuthor"}}""");

        Assert.Equal("done", StatusOf(sent));
        Assert.Empty(script.Requests);
        await Factory.WithDbAsync(db =>
        {
            Assert.True(db.AgentRequests.IgnoreQueryFilters().Any(request => request.OrgId == world.OrgId && request.UserId == world.OwnerId));
            return Task.CompletedTask;
        });
    }

    [PostgresFact]
    public async Task Suggestion_WithAYes_AnswersWithTheConversationAlreadyUnderWay()
    {
        var world = await WorldAsync(withCleaning: false);
        await Factory.WithDbAsync(async db =>
        {
            db.OperatorActions.AddRange(new[] { 1, 4, 8, 13, 20 }.Select(days => new OperatorAction
            {
                OrgId = world.OrgId,
                UserId = world.OwnerId,
                ActionCode = OperatorActionCodes.MessageSend,
                SubjectType = AgentSubjectTypes.Booking,
                PropertyId = world.Trastevere.Id,
                Moment = "arrival-1d",
                Conditions = $"{OperatorActionConditions.ChoiceByHand} {OperatorActionConditions.LateArrival}",
                OccurredAt = RomeCalendar.StartOfDayUtc(RomeCalendar.DateInRome(Now).AddDays(-days)).AddHours(1),
            }));
            await db.SaveChangesAsync();
        });
        await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAutomationSuggestions>().RecognizeAsync(world.OrgId, world.OwnerId, null, CancellationToken.None));
        var client = Client(world.OwnerId);
        var suggestion = Assert.Single((await ReadAsync(await client.GetAsync("/api/agents/suggestions"))).EnumerateArray());
        Thinks(Understood("automation", "Scrivere a chi arriva tardi", starts: ["beforeCheckin"], question: Ask("Che cosa gli scrivo?")));

        var opened = Known(await ReadAsync(await client.PostAsync($"/api/agents/suggestions/{IdOf(suggestion)}/accept", null)));

        Assert.Equal(("asking", "Che cosa gli scrivo?"), (StatusOf(opened), opened.GetProperty("question").GetProperty("text").GetString()));
        Assert.Equal(opened.GetRawText(), (await ReadAsync(await client.GetAsync($"{Url}/{IdOf(opened)}"))).GetRawText());
    }

    [PostgresFact]
    public async Task Flow_ThatChangedHands_SaysWhoHadIt()
    {
        var world = await WorldAsync(withCleaning: false);
        var member = await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var flowId = await FlowAsync(world.OrgId, member, "Pulizie di chi va via", on: false);
        await InOrgAsync(world.OrgId, services => services.GetRequiredService<IOrgMembershipService>().DeactivateAsync(member));
        var client = Client(world.OwnerId);

        var notice = Assert.Single((await ReadAsync(await client.GetAsync("/api/agents/notices"))).EnumerateArray());
        var flow = await ReadAsync(await client.GetAsync($"/api/agents/flows/{flowId}"));

        HasTheNamesOf("notice", notice);
        Assert.Equal((flowId, "applied", notice.GetProperty("toVersion").GetInt32()), (notice.GetProperty("flowId").GetGuid(), notice.GetProperty("status").GetString(), notice.GetProperty("fromVersion").GetInt32()));
        Assert.Equal((member, "Membro Org"), (notice.GetProperty("previousOwner").GetProperty("id").GetString(), notice.GetProperty("previousOwner").GetProperty("name").GetString()));
        Assert.Equal(notice.GetRawText(), flow.GetProperty("notice").GetRawText());
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string url, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return Known(await ReadAsync(await client.PostAsync(url, content)));
    }

    private static JsonElement Known(JsonElement request)
    {
        HasTheNamesOf("request", request);
        return Shown(request);
    }

    private static void HasTheNamesOf(string what, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            Assert.All(value.EnumerateArray(), item => HasTheNamesOf(what, item));
            return;
        }

        if (value.ValueKind != JsonValueKind.Object || !Names.TryGetValue(what, out var names))
            return;

        Assert.Equal(names.Split(','), value.EnumerateObject().Select(member => member.Name));
        foreach (var member in value.EnumerateObject())
        {
            if (Values.TryGetValue($"{what}.{member.Name}", out var values))
                Assert.Contains(member.Value.GetString(), values.Split(','));
            HasTheNamesOf(member.Name, member.Value);
        }
    }
}
