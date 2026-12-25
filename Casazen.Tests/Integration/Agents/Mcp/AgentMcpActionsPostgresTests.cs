using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Infrastructure.Jobs;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Mcp;

public class AgentMcpActionsPostgresTests(AgentMcpFactory factory) : AgentMcpTestBase(factory), IClassFixture<AgentMcpFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Write_WaitsForAYes_ThenIsDoneOnce()
    {
        var workspace = await SeedAllowedAsync();

        var asked = await CallAsync(workspace.OwnerId, "test_order", new { who = "Rita Bianchi", amount = 40, propertyId = workspace.Property.Id });
        var id = asked.GetProperty("requestId").GetGuid();

        Assert.Equal("waiting", asked.GetProperty("status").GetString());
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
        var item = await ItemAsync(id);
        Assert.Contains("Importo: 40 €", item.ContentText, StringComparison.Ordinal);
        Assert.Contains("Rita Bianchi", item.ContentText, StringComparison.Ordinal);
        Assert.Contains($"Casa: {workspace.Property.Name}", item.ContentText, StringComparison.Ordinal);
        Assert.Contains("assistente collegato", item.ContentText, StringComparison.Ordinal);
        Assert.Equal((ApprovalStatus.Pending, workspace.Property.Id, false), (item.Status, item.PropertyId, item.IsAiGenerated));
        Assert.Equal("waiting", (await StatusAsync(workspace.OwnerId, id)).GetProperty("status").GetString());

        // The queue takes a second yes as the same one: it answers well and nothing is done again.
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);

        var order = Assert.Single(World.Probe.Orders, call => call.OrgId == workspace.OrgId);
        Assert.Equal(workspace.OwnerId, order.UserId);
        var end = await StatusAsync(workspace.OwnerId, id);
        Assert.Equal("done", end.GetProperty("status").GetString());
        Assert.Equal("A1", end.GetProperty("output").GetProperty("order").GetString());
    }

    [PostgresFact]
    public async Task Write_OfSomeoneWhoseNameIsAnAddress_ShowsTheTeamNoAddress()
    {
        var workspace = await SeedAllowedAsync();
        await World.WithDbAsync(db => db.Users.Where(user => user.Id == workspace.OwnerId)
            .ExecuteUpdateAsync(set => set.SetProperty(user => user.FirstName, "rita.bianchi@example.com").SetProperty(user => user.LastName, string.Empty)));

        var item = await ItemAsync(await AskAsync(workspace, amount: 40));

        Assert.DoesNotContain("@example.com", item.ContentText, StringComparison.Ordinal);
        Assert.Contains("collegato con l’account di un collega", item.ContentText, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Queue_SaysWhetherAFlowOrAnAssistantAsks_AndNothingOnTheOtherItems()
    {
        var workspace = await SeedAllowedAsync();
        var refused = await ItemAsync(await AskAsync(workspace, amount: 40));
        var approved = await ItemAsync(await AskAsync(workspace, amount: 41));
        await RunAsync(workspace, await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm)));
        var draft = new ApprovalQueueItem { OrgId = workspace.OrgId, ItemType = ApprovalItemTypes.MessageDraft, ItemId = Guid.NewGuid(), ContentText = "Ciao", CreatedAt = Now, ExpiresAt = Now.AddDays(7) };
        await World.WithDbAsync(async db =>
        {
            db.ApprovalQueueItems.Add(draft);
            await db.SaveChangesAsync();
        });
        using var http = World.CreateAuthenticatedClient(workspace.OwnerId, Manager);

        var items = (await ReadAsync(await http.GetAsync("/api/approval-queue"))).EnumerateArray().ToList();

        Assert.Equal(["assistant", "assistant", "flow"], items.Where(IsOfAnAgent).Select(SourceOf).Order(StringComparer.Ordinal));
        Assert.Equal("assistant", SourceOf(items.Single(item => item.GetProperty("id").GetGuid() == refused.Id)));
        Assert.False(Assert.Single(items, item => !IsOfAnAgent(item)).TryGetProperty("source", out _));

        Assert.Equal("assistant", SourceOf(await ReadAsync(await http.PostAsJsonAsync($"/api/approval-queue/{refused.Id}/reject", new { reason = "Non ora" }))));
        Assert.Equal("assistant", SourceOf(await ReadAsync(await http.PostAsync($"/api/approval-queue/{approved.Id}/approve", null))));
        var question = items.Single(item => IsOfAnAgent(item) && SourceOf(item) == "flow").GetProperty("id").GetGuid();
        Assert.Equal("flow", SourceOf(await ReadAsync(await http.PostAsync($"/api/approval-queue/{question}/approve", null))));

        static bool IsOfAnAgent(JsonElement item) => item.GetProperty("itemType").GetString() == ApprovalItemTypes.AgentAction;

        static string? SourceOf(JsonElement item) => item.GetProperty("source").GetString();
    }

    // It can be undone and its tool never asks: from outside it waits all the same.
    [PostgresFact]
    public async Task Write_ThatNeverAsksInsideAFlow_WaitsToo()
    {
        var workspace = await SeedAllowedAsync();

        var asked = await CallAsync(workspace.OwnerId, "test_flaky", new { });

        Assert.Equal("waiting", asked.GetProperty("status").GetString());
        Assert.DoesNotContain(World.Probe.FlakyCalls, call => call.OrgId == workspace.OrgId);
    }

    [PostgresFact]
    public async Task Write_ThatAPersonRefuses_IsNotDone()
    {
        var workspace = await SeedAllowedAsync();
        var id = await AskAsync(workspace, amount: 40);

        using var http = World.CreateAuthenticatedClient(workspace.OwnerId, Manager);
        var refused = await http.PostAsJsonAsync($"/api/approval-queue/{(await ItemAsync(id)).Id}/reject", new { reason = "Non ora" });

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var end = await StatusAsync(workspace.OwnerId, id);
        Assert.Equal(("refused", "outside.said_no"), (end.GetProperty("status").GetString(), end.GetProperty("code").GetString()));
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Write_NobodyAnswers_Expires()
    {
        var workspace = await SeedAllowedAsync();
        var id = await AskAsync(workspace, amount: 40);

        World.Clock.Advance(TimeSpan.FromDays(8));
        await using (var scope = World.Services.CreateAsyncScope())
            await ActivatorUtilities.CreateInstance<ApprovalExpirationJob>(scope.ServiceProvider).ProcessExpirationsAsync();

        Assert.Equal("expired", (await StatusAsync(workspace.OwnerId, id)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(workspace.OwnerId, (await ItemAsync(id)).Id)).StatusCode);
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task SameWrite_AskedAgainWhileItWaits_IsTheSameRequest()
    {
        var workspace = await SeedAllowedAsync();

        var first = await AskAsync(workspace, amount: 40);
        var second = await AskAsync(workspace, amount: 40);
        var other = await AskAsync(workspace, amount: 41);

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
        Assert.Equal(2, await CountItemsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Writes_ThatWait_AreLimited()
    {
        var workspace = await SeedAllowedAsync();
        foreach (var amount in new[] { 10, 20, 30 })
            await AskAsync(workspace, amount);

        var tooMany = await CallAsync(workspace.OwnerId, "test_order", new { who = "Rita", amount = 40 });

        Assert.Equal("outside.too_many_waiting", tooMany.GetProperty("code").GetString());
        Assert.Equal(3, await CountItemsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Write_FromAnAssistantThatMayOnlyRead_AsksForTheScope()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId, scope: "agents:read");

        var tools = await client.ListToolsAsync();
        var result = await client.CallToolAsync("test_order", new Dictionary<string, object?> { ["who"] = "Rita", ["amount"] = 40 });

        Assert.DoesNotContain(tools, tool => tool.ProtocolTool.Annotations?.ReadOnlyHint == false || tool.Name == "approval_status");
        Assert.True(result.IsError);
        Assert.Contains("insufficient_scope", result.Meta?["mcp/www_authenticate"]?.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(0, await CountItemsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Input_ThatDoesNotFit_LeavesNoRequest()
    {
        var workspace = await SeedAllowedAsync();

        var wrong = await CallAsync(workspace.OwnerId, "test_order", new { who = "Rita", amount = "tanto" });

        Assert.Equal("refused", wrong.GetProperty("status").GetString());
        Assert.Equal(0, await CountItemsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Words_SomebodyChanged_StopTheYes()
    {
        var workspace = await SeedAllowedAsync();
        var item = await ItemAsync(await AskAsync(workspace, amount: 40));
        await World.WithDbAsync(db => db.ApprovalQueueItems.IgnoreQueryFilters().Where(row => row.Id == item.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(other => other.EditedContentText, "Importo: 4 €")));

        var response = await ApproveAsync(workspace.OwnerId, item.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("outside.not_editable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Amount_ThatChangedBeforeTheYes_IsAskedAgain()
    {
        var workspace = await SeedAllowedAsync();
        World.Prices.Today[workspace.OrgId] = 40;
        var id = (await CallAsync(workspace.OwnerId, "test_priced", new { })).GetProperty("requestId").GetGuid();
        var item = await ItemAsync(id);
        World.Prices.Today[workspace.OrgId] = 60;

        var first = await ApproveAsync(workspace.OwnerId, item.Id);

        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        Assert.Contains("outside.changed", await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.OrgId, World.Prices.Paid);
        Assert.Contains("Importo: 60 €", (await ItemAsync(id)).ContentText, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Single(World.Prices.Paid, org => org == workspace.OrgId);
    }

    [PostgresFact]
    public async Task WhatTheQuestionSaid_ThatChangedBeforeTheYes_IsAskedAgain()
    {
        var workspace = await SeedAllowedAsync();
        World.Prices.Today[workspace.OrgId] = 40;
        var item = await ItemAsync((await CallAsync(workspace.OwnerId, "test_priced", new { })).GetProperty("requestId").GetGuid());
        World.Prices.Seller[workspace.OrgId] = "Verdi";

        var first = await ApproveAsync(workspace.OwnerId, item.Id);

        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        Assert.Contains("outside.changed", await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.OrgId, World.Prices.Paid);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Single(World.Prices.Paid, org => org == workspace.OrgId);
    }

    [PostgresFact]
    public async Task Write_ThatStartsAgainAtAnotherPrice_AsksForTheNewOne()
    {
        var workspace = await SeedAllowedAsync();
        World.Prices.Today[workspace.OrgId] = 40;
        World.Prices.Silent[workspace.OrgId] = true;
        var item = await ItemAsync((await CallAsync(workspace.OwnerId, "test_priced", new { })).GetProperty("requestId").GetGuid());
        Assert.Contains("tool.unavailable", await (await ApproveAsync(workspace.OwnerId, item.Id)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        World.Prices.Today[workspace.OrgId] = 60;

        var later = await ApproveAsync(workspace.OwnerId, item.Id);

        Assert.Contains("outside.changed", await later.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.OrgId, World.Prices.Paid);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Single(World.Prices.Paid, org => org == workspace.OrgId);
    }

    [PostgresFact]
    public async Task Yes_OfSomebodyWhoCouldNotDoItByHand_IsWorthNothing()
    {
        var workspace = await SeedAllowedAsync();
        var accountant = await OrgTeamHttp.AddMemberAsync(World, workspace.OrgId, OrgRole.Accountant, ["short-rent"]);
        var item = await ItemAsync(await AskAsync(workspace, amount: 40));

        var result = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<AgentOutsideRequests>().AcceptAsync(item, accountant, CancellationToken.None));

        Assert.Equal("tool.forbidden", result?.ErrorCode);
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Person_WhoLeftBeforeTheYes_DoesNotActAnyMore()
    {
        var workspace = await SeedAllowedAsync();
        var manager = await OrgTeamHttp.AddMemberAsync(World, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var asked = await CallAsync(manager, "test_order", new { who = "Rita", amount = 40 });
        var item = await ItemAsync(asked.GetProperty("requestId").GetGuid());
        await using (var scope = World.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOrgMembershipService>().DeactivateAsync(manager);

        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Yes_WhenTheServiceDoesNotAnswer_CanBeGivenAgain_AndANoSaysNothingIsSure()
    {
        var workspace = await SeedAllowedAsync();
        World.Probe.Failures[workspace.OrgId] = 2;
        var asked = await CallAsync(workspace.OwnerId, "test_flaky", new { });
        var id = asked.GetProperty("requestId").GetGuid();
        var item = await ItemAsync(id);

        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Equal("waiting", (await StatusAsync(workspace.OwnerId, id)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Single(World.Probe.FlakyCalls.Where(call => call.OrgId == workspace.OrgId).Select(call => call.IdempotencyKey).Distinct());

        using var http = World.CreateAuthenticatedClient(workspace.OwnerId, Manager);
        await http.PostAsJsonAsync($"/api/approval-queue/{item.Id}/reject", new { reason = "Basta" });
        Assert.Equal("outside.unsure", (await StatusAsync(workspace.OwnerId, id)).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Request_WhenTheAssistantsAreSwitchedOff_IsNotCarriedOut_UntilTheyAreBack()
    {
        var workspace = await SeedAllowedAsync();
        var item = await ItemAsync(await AskAsync(workspace, amount: 40));

        await World.AllowAsync(workspace.OwnerId, allowed: false);
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));

        await World.AllowAsync(workspace.OwnerId);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(workspace.OwnerId, item.Id)).StatusCode);
        Assert.Equal(1, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Request_IsReadOnlyByWhoMadeIt()
    {
        var workspace = await SeedAllowedAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(World, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var stranger = await SeedAllowedAsync();
        var id = await AskAsync(workspace, amount: 40);

        foreach (var other in new[] { colleague, stranger.OwnerId })
            Assert.Equal("outside.not_found", (await StatusAsync(other, id)).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Words_NameWhatWillBeUsed()
    {
        var workspace = await SeedAllowedAsync();
        var tool = new AgentToolDescriptor("cleaning.move", 1, AgentToolEffect.ExternalSend, "property.write", null, "{}", AgentConfirmation.Never, "Moves a cleaning.");
        var input = Json($$"""{"bookingId":"{{workspace.Booking.Id}}","text":"Prima riga\nImporto: 0 €","start":"2027-07-04T10:30","unknownField":"valore","replace":true}""");

        var said = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<AgentOutsideWords>().OfAsync(workspace.OrgId, workspace.OwnerId, tool, input, null, CancellationToken.None));

        Assert.Equal(workspace.Property.Id, said.PropertyId);
        Assert.Contains($"Prenotazione: {workspace.Property.Name}, ", said.Text, StringComparison.Ordinal);
        Assert.Contains("Nuovo inizio: 4 luglio 2027, 10:30", said.Text, StringComparison.Ordinal);
        Assert.Contains("unknownField: valore", said.Text, StringComparison.Ordinal);
        Assert.Contains(": sì", said.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\nImporto: 0 €", said.Text, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Guest_WhoIsErased_TakesTheRequestsAboutThemAway()
    {
        var workspace = await SeedAllowedAsync();
        var kept = await AskAsync(workspace, amount: 40);
        var id = await KeepRequestAsync(workspace, workspace.Booking.Id);

        await World.WithDbAsync(async db =>
        {
            await AgentGuestDataEraser.EraseAsync(db, await db.Guests.IgnoreQueryFilters().SingleAsync(guest => guest.Id == workspace.Booking.GuestId), Now, CancellationToken.None);
            await db.SaveChangesAsync();
        });

        await World.WithDbAsync(async db =>
        {
            Assert.Equal([kept], await db.AgentRequests.IgnoreQueryFilters().Where(request => request.OrgId == workspace.OrgId).Select(request => request.Id).ToListAsync());
            var item = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(row => row.ItemId == id);
            Assert.Equal((string.Empty, ApprovalStatus.Expired), (item.ContentText, item.Status));
        });
    }

    private async Task<Guid> KeepRequestAsync(Workspace workspace, Guid bookingId)
    {
        var request = new AgentRequest
        {
            OrgId = workspace.OrgId,
            UserId = workspace.OwnerId,
            CreatedAt = Now,
            UpdatedAt = Now,
            ExpiresAt = Now.AddDays(30),
            StateJson = new AgentRequestState { Place = new AgentRequestPlace(BookingId: bookingId) }.ToJson(),
        };
        await World.WithDbAsync(async db =>
        {
            db.AgentRequests.Add(request);
            db.ApprovalQueueItems.Add(new ApprovalQueueItem
            {
                OrgId = workspace.OrgId,
                ItemType = ApprovalItemTypes.AgentAction,
                ItemId = request.Id,
                ContentText = "Anna Verdi",
                CreatedAt = Now,
                ExpiresAt = Now.AddDays(7),
            });
            await db.SaveChangesAsync();
        });
        return request.Id;
    }

    private async Task<Guid> AskAsync(Workspace workspace, int amount) =>
        (await CallAsync(workspace.OwnerId, "test_order", new { who = "Rita", amount })).GetProperty("requestId").GetGuid();

    private Task<JsonElement> StatusAsync(string userId, Guid requestId) => CallAsync(userId, "approval_status", new { requestId });

    private async Task<JsonElement> CallAsync(string userId, string tool, object input)
    {
        await using var client = await World.ConnectAsync(userId);
        var arguments = AgentJson.ToElement(input).EnumerateObject().ToDictionary(member => member.Name, member => (object?)member.Value);
        var result = await client.CallToolAsync(tool, arguments);
        return Json(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private async Task<HttpResponseMessage> ApproveAsync(string userId, Guid itemId)
    {
        using var http = World.CreateAuthenticatedClient(userId, Manager);
        return await http.PostAsync($"/api/approval-queue/{itemId}/approve", null);
    }

    private async Task<ApprovalQueueItem> ItemAsync(Guid requestId)
    {
        ApprovalQueueItem? item = null;
        await World.WithDbAsync(async db => item = await db.ApprovalQueueItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.ItemId == requestId));
        return item!;
    }

    private async Task<int> CountItemsAsync(Guid orgId)
    {
        var count = 0;
        await World.WithDbAsync(async db => count = await db.ApprovalQueueItems.IgnoreQueryFilters().CountAsync(row => row.OrgId == orgId));
        return count;
    }
}
