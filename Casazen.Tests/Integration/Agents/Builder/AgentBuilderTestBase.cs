using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>A small business to talk about: two houses, a cleaner, two people called Marco, a guest, a flow that is on and the address of a shop somebody confirmed.</summary>
internal sealed record BuilderWorld(Guid OrgId, string OwnerId, Property Trastevere, Property Navigli, Guid Splendor, Guid MarcoRiva, Guid MarcoSala, Booking Booking, Guid Cleaning)
{
    public const string CleaningName = "Pulizie tra i soggiorni";
    public const string Shop = "ordini.example.com";
    public const string GuestFirstName = "Ginevra";
    public const string GuestLastName = "Quaranta";
    public const string OwnerLastName = "Belfiore";
}

public abstract class AgentBuilderTestBase(AgentBuilderFactory factory) : AgentLearningTestBase(factory)
{
    protected const string Url = "/api/agents/requests";

    private static readonly string[] Placeholders = ["[ospite", "[fornitore", "[proprietario", "[persona", "[prenotazione", "[email]", "[tel]", "[omesso]", "house_1", "supplier_1", "guest_1", "owner_1", "colleague_1", "booking_1", "flow_1", "email_1", "phone_1"];

    protected new AgentBuilderFactory Factory { get; } = factory;

    private protected async Task<BuilderWorld> WorldAsync(bool withCleaning = true)
    {
        var workspace = await SeedAsync("Casa Trastevere (TEST)");
        var navigli = await SeedHouseAsync(workspace.OwnerId, "Casa Navigli (TEST)");
        var booking = await Factory.SeedBookingAsync(workspace.House, Now.Date.AddDays(3));
        await Factory.WithDbAsync(async db =>
        {
            await db.Guests.IgnoreQueryFilters().Where(guest => guest.Id == booking.GuestId)
                .ExecuteUpdateAsync(set => set.SetProperty(guest => guest.FirstName, BuilderWorld.GuestFirstName).SetProperty(guest => guest.LastName, BuilderWorld.GuestLastName));
            db.PropertyOwners.Add(new PropertyOwner { OrgId = workspace.OrgId, FirstName = "Ettore", LastName = BuilderWorld.OwnerLastName, Email = "belfiore@example.com" });
            db.AgentWebhookTargets.Add(new AgentWebhookTarget
            {
                OrgId = workspace.OrgId,
                Key = BuilderWorld.Shop,
                Host = BuilderWorld.Shop,
                Url = $"https://{BuilderWorld.Shop}/nuovo",
                Secret = "segreto-di-prova",
                Status = AgentWebhookTargetStatus.Confirmed,
                CreatedByUserId = workspace.OwnerId,
                ConfirmedByUserId = workspace.OwnerId,
                ConfirmedAt = Now,
                CreatedAt = Now,
            });
            await db.SaveChangesAsync();
        });
        return new BuilderWorld(
            workspace.OrgId, workspace.OwnerId, workspace.House, navigli,
            await SupplierAsync(workspace.OrgId, "Pulizie Splendor TEST"), await SupplierAsync(workspace.OrgId, "Marco Riva TEST"), await SupplierAsync(workspace.OrgId, "Marco Sala TEST"),
            booking, withCleaning ? await FlowAsync(workspace.OrgId, workspace.OwnerId, BuilderWorld.CleaningName) : Guid.Empty);
    }

    private protected async Task<Guid> SupplierAsync(Guid orgId, string name)
    {
        var (_, supplierOrgId) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        await Factory.WithDbAsync(async db =>
        {
            db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(orgId, supplierOrgId));
            (await db.Orgs.IgnoreQueryFilters().SingleAsync(org => org.Id == supplierOrgId)).DisplayName = name;
            (await db.SupplierProfiles.IgnoreQueryFilters().SingleAsync(profile => profile.OrgId == supplierOrgId)).LegalName = name;
            await db.SaveChangesAsync();
        });
        return supplierOrgId;
    }

    /// <summary>A flow that finds a cleaner and asks them, after every departure.</summary>
    private protected Task<Guid> FlowAsync(Guid orgId, string userId, string name, IReadOnlyList<Guid>? houses = null, bool on = true) => InOrgAsync(orgId, async services =>
    {
        const string Definition = """
            {
              "schema": 2,
              "goal": { "text": "Ogni casa è pulita prima dell'arrivo", "checks": ["cleaning.completed"], "deadline": { "before": "nextArrival", "minutes": 60 } },
              "triggers": [{ "kind": "event", "event": "checkoutOccurred" }],
              "steps": [
                { "key": "pulizie", "kind": "agent", "agentName": "Pulizie", "name": { "it": "Trova chi pulisce", "en": "Finds a cleaner" }, "tools": ["cleaning.find_window", "supplier.request"] },
                { "key": "controllo", "kind": "check", "after": ["pulizie"], "input": ["cleaning.completed"], "name": { "it": "Casa pronta", "en": "House ready" } }
              ],
              "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
              "ask": ["amount.over_limit", "deadline.at_risk"]
            }
            """;
        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(orgId, userId, new AgentFlowDraft(name, AgentFlowDefinition.Parse(JsonDocument.Parse(Definition).RootElement), AgentAutonomy.WithinLimits, houses), CancellationToken.None);
        if (on)
            await flows.ActivateAsync(orgId, userId, flow.Flow.Id, CancellationToken.None);
        return flow.Flow.Id;
    });

    /// <summary>What the model will answer, in order.</summary>
    protected ScriptedAgentModel Thinks(params object[] answers)
    {
        var script = Factory.Mind.New();
        foreach (var answer in answers)
        {
            if (answer is Call call)
                script.Calls(call.Tool, call.Input);
            else
                script.Answers(answer);
        }

        return script;
    }

    protected static Task<HttpResponseMessage> PostAsync(HttpClient client, string text, Guid? flowId = null, object? context = null) => client.PostAsJsonAsync(Url, new { text, flowId, context });

    protected async Task<JsonElement> StartAsync(HttpClient client, string text, Guid? flowId = null, object? context = null) => Shown(await ReadAsync(await PostAsync(client, text, flowId, context)));

    protected static Task<HttpResponseMessage> PostAnswerAsync(HttpClient client, JsonElement request, string answer) => client.PostAsJsonAsync($"{Url}/{IdOf(request)}/answers", new { answer });

    protected async Task<JsonElement> AnswerAsync(HttpClient client, JsonElement request, string answer) => Shown(await ReadAsync(await PostAnswerAsync(client, request, answer)));

    protected static Task<HttpResponseMessage> PostConfirmAsync(HttpClient client, JsonElement request, string choice, string? autonomy = null) =>
        client.PostAsJsonAsync($"{Url}/{IdOf(request)}/confirm", new { choice, autonomy });

    protected async Task<JsonElement> ConfirmAsync(HttpClient client, JsonElement request, string choice, string? autonomy = null) => Shown(await ReadAsync(await PostConfirmAsync(client, request, choice, autonomy)));

    protected async Task<JsonElement> GetAsync(HttpClient client, JsonElement request) => Shown(await ReadAsync(await client.GetAsync($"{Url}/{IdOf(request)}")));

    /// <summary>Whatever the app shows has the names of the people and never what the AI reads in their place.</summary>
    protected static JsonElement Shown(JsonElement request)
    {
        var texts = request.EnumerateObject().Where(member => member.Name != "id").Select(member => member.Value.GetRawText());
        Assert.All(texts, text => Assert.All(Placeholders, placeholder => Assert.DoesNotContain(placeholder, text, StringComparison.OrdinalIgnoreCase)));
        return request;
    }

    protected static Guid IdOf(JsonElement request) => request.GetProperty("id").GetGuid();

    protected static string StatusOf(JsonElement request) => request.GetProperty("status").GetString()!;

    protected static string[] KindsOf(JsonElement request) => [.. request.GetProperty("proposal").GetProperty("steps").EnumerateArray().Select(step => step.GetProperty("kind").GetString()!)];

    protected static JsonElement DefinitionOf(JsonElement request) => request.GetProperty("proposal").GetProperty("definition");

    protected static string? FactOf(JsonElement request, string label) =>
        request.GetProperty("proposal").GetProperty("facts").EnumerateArray().FirstOrDefault(fact => fact.GetProperty("label").GetString() == label) is { ValueKind: JsonValueKind.Object } found
            ? found.GetProperty("value").GetString()
            : null;

    protected static string[] OptionsOf(JsonElement request) => [.. request.GetProperty("question").GetProperty("options").EnumerateArray().Select(option => option.GetProperty("label").GetString()!)];

    protected static string KeyOf(JsonElement request, string label) =>
        request.GetProperty("question").GetProperty("options").EnumerateArray().First(option => option.GetProperty("label").GetString() == label).GetProperty("key").GetString()!;

    protected static string[] SaidBy(JsonElement request, string from) =>
        [.. request.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("from").GetString() == from).Select(message => message.GetProperty("text").GetString()!)];

    protected async Task<List<AgentFlow>> FlowsAsync(Guid orgId)
    {
        List<AgentFlow> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.AgentFlows.IgnoreQueryFilters().AsNoTracking().Where(flow => flow.OrgId == orgId && flow.DeletedAt == null).OrderBy(flow => flow.CreatedAt).ToListAsync());
        return rows;
    }

    protected async Task<AgentRequest> StoredAsync(Guid requestId)
    {
        AgentRequest? row = null;
        await Factory.WithDbAsync(async db => row = await db.AgentRequests.IgnoreQueryFilters().AsNoTracking().SingleAsync(request => request.Id == requestId));
        return row!;
    }
}
