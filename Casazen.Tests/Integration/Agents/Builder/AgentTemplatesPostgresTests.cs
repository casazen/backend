using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The ready flows: who sees which, and the road from choosing one to having it switched on without a word to the AI.</summary>
public class AgentTemplatesPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    private const string Templates = "/api/agents/templates";
    private const string CleaningIt = "Pulizie tra i soggiorni";

    [PostgresFact]
    public async Task List_SaysWhatEachFlowDoes_InTheLanguageOfTheRequest()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        var italian = await ReadAsync(await client.GetAsync(Templates));
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
        var english = await ReadAsync(await client.GetAsync(Templates));

        Assert.All(italian.EnumerateArray(), flow => Assert.Equal(["key", "name", "description", "kinds", "usesAi"], flow.EnumerateObject().Select(member => member.Name)));
        var cleaning = Of(italian, CleaningsBetweenStays.Key);
        Assert.Equal(CleaningIt, cleaning.GetProperty("name").GetString());
        Assert.Equal(["agent", "check"], cleaning.GetProperty("kinds").EnumerateArray().Select(kind => kind.GetString()));
        Assert.True(cleaning.GetProperty("usesAi").GetBoolean());
        var payment = Of(italian, PaySupplierAfterCheckFlow.Key);
        Assert.Equal(["check", "builtin"], payment.GetProperty("kinds").EnumerateArray().Select(kind => kind.GetString()));
        Assert.False(payment.GetProperty("usesAi").GetBoolean());
        Assert.Equal(KeysOf(italian), KeysOf(english));
        Assert.NotEqual(CleaningIt, Of(english, CleaningsBetweenStays.Key).GetProperty("name").GetString());
    }

    [PostgresFact]
    public async Task List_LeavesOutWhatThePersonCannotDo_AndTheSameFlowCannotBeStarted()
    {
        var workspace = await SeedAsync();
        var accountant = Client(await MemberAsync(workspace, OrgRole.Accountant));

        Assert.Contains(CleaningsBetweenStays.Key, KeysOf(await ReadAsync(await Client(workspace.OwnerId).GetAsync(Templates))));
        Assert.DoesNotContain(CleaningsBetweenStays.Key, KeysOf(await ReadAsync(await accountant.GetAsync(Templates))));
        await ProblemAsync(await ChooseAsync(accountant, CleaningsBetweenStays.Key), HttpStatusCode.NotFound, "agent_template_not_found");
        await ProblemAsync(await ChooseAsync(Client(workspace.OwnerId), "sbagliato"), HttpStatusCode.NotFound, "agent_template_not_found");
        Assert.Equal(0, await RequestsAsync(workspace.OrgId));
    }

    // Nothing here could be switched on without the module, not even a flow that is only controls and scripts.
    [PostgresFact]
    public async Task List_WithoutTheModuleOfTheAi_IsEmpty()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            var org = await db.Orgs.IgnoreQueryFilters().SingleAsync(item => item.Id == workspace.OrgId);
            org.CommercialCatalog = CommercialCatalogs.Base31;
            org.CommercialRoomAllowance = 1;
            org.PlanTier = PlanTier.Starter;
            org.CommercialPaymentConfirmed = true;
            org.SubscriptionId = $"sub_{Guid.NewGuid():N}";
            org.SubscriptionStatus = SubscriptionStatus.Active;
            org.CommercialPaidAddonsJson = "[]";
            await db.SaveChangesAsync();
        });

        Assert.Empty(KeysOf(await ReadAsync(await Client(workspace.OwnerId).GetAsync(Templates))));
        await ProblemAsync(await ChooseAsync(Client(workspace.OwnerId), CleaningsBetweenStays.Key), HttpStatusCode.NotFound, "agent_template_not_found");
    }

    [PostgresFact]
    public async Task Choosing_OpensADraft_ThatIsTriedAndSwitchedOnLikeAnyOther_WithoutTheAi()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        Thinks();

        var draft = Shown(await ReadAsync(await ChooseAsync(client, CleaningsBetweenStays.Key)));

        Assert.Equal("proposal", StatusOf(draft));
        Assert.Equal(["Usa il flusso pronto «Pulizie tra i soggiorni»"], SaidBy(draft, "you"));
        Assert.Single(SaidBy(draft, "casazen"));
        Assert.Equal(CleaningIt, draft.GetProperty("proposal").GetProperty("name").GetString());
        Assert.Equal(["agent", "check", "check", "agent", "check"], KindsOf(draft));
        Assert.Equal("Tutte", FactOf(draft, "Case"));
        Assert.Equal(60, DefinitionOf(draft).GetProperty("limits").GetProperty("maxAmount").GetDecimal());
        Assert.Equal(draft.GetRawText(), (await GetAsync(client, draft)).GetRawText());
        Assert.Empty(await FlowsAsync(workspace.OrgId));

        var tried = await ConfirmAsync(client, draft, "create");
        var done = await ConfirmAsync(client, tried, "create", "ask");

        Assert.Equal(("ready", "done"), (StatusOf(tried), StatusOf(done)));
        var flow = Assert.Single(await FlowsAsync(workspace.OrgId));
        Assert.Equal((CleaningIt, AgentFlowStatus.Active, AgentAutonomy.Ask, workspace.OwnerId, 60m), (flow.Name, flow.Status, flow.Autonomy, flow.OwnerUserId, flow.MaxAmount));
        Assert.Null(flow.PropertyIds);
        Assert.Empty(Factory.Mind.Sent);
    }

    [PostgresFact]
    public async Task Choosing_TheSameFlowAgain_TakesAFreeName_AndSaysThatTheJobIsAlreadyDone()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        await ConfirmAsync(client, await ConfirmAsync(client, await ReadAsync(await ChooseAsync(client, CleaningsBetweenStays.Key)), "create"), "create", "ask");

        var again = Shown(await ReadAsync(await ChooseAsync(client, CleaningsBetweenStays.Key)));

        Assert.Equal("proposal", StatusOf(again));
        Assert.Equal($"{CleaningIt} (2)", again.GetProperty("proposal").GetProperty("name").GetString());
        Assert.Contains($"«{CleaningIt}»", SaidBy(again, "casazen")[^1]);
    }

    [PostgresFact]
    public async Task Choosing_ByWhoSeesOnlySomeHouses_WorksOnThose()
    {
        var workspace = await SeedAsync();
        var other = await SeedHouseAsync(workspace.OwnerId, "Casa Navigli (TEST)");
        var helper = await MemberAsync(workspace, OrgRole.Collaborator);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(member => member.UserId == helper)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = helper, PropertyId = other.Id });
            await db.SaveChangesAsync();
        });

        var draft = Shown(await ReadAsync(await ChooseAsync(Client(helper), PaySupplierAfterCheckFlow.Key)));

        Assert.Equal("Casa Navigli (TEST)", FactOf(draft, "Case"));
        Assert.Equal(["check", "builtin", "builtin"], KindsOf(draft));
        await ProblemAsync(await Client(workspace.OwnerId).GetAsync($"{Url}/{IdOf(draft)}"), HttpStatusCode.NotFound, "agent_request_not_found");
    }

    private static Task<HttpResponseMessage> ChooseAsync(HttpClient client, string key) => client.PostAsync($"{Templates}/{key}", null);

    private static string[] KeysOf(JsonElement list) => [.. list.EnumerateArray().Select(flow => flow.GetProperty("key").GetString()!)];

    private static JsonElement Of(JsonElement list, string key) => list.EnumerateArray().Single(flow => flow.GetProperty("key").GetString() == key);

    private async Task<int> RequestsAsync(Guid orgId)
    {
        var count = 0;
        await Factory.WithDbAsync(async db => count = await db.AgentRequests.IgnoreQueryFilters().CountAsync(request => request.OrgId == orgId));
        return count;
    }
}

public class AgentTemplatesOffPostgresTests(AgentBuilderOffFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderOffFactory>
{
    [PostgresFact]
    public async Task WithTheBuilderOff_NothingAnswers()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/templates")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/agents/templates/{CleaningsBetweenStays.Key}", null)).StatusCode);
    }
}
