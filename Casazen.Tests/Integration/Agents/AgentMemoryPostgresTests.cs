using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentMemoryPostgresTests(AgentLearningFactory factory) : AgentLearningTestBase(factory), IClassFixture<AgentLearningFactory>
{
    private const string Url = "/api/agents/memory";

    private static Guid IdOf(JsonElement memory) => memory.GetProperty("id").GetGuid();

    private static string? TextOf(JsonElement memory) => memory.GetProperty("text").GetString();

    private static async Task<List<JsonElement>> ListAsync(HttpClient client, string query = "") => [.. (await ReadAsync(await client.GetAsync(Url + query))).EnumerateArray()];

    private Task<IReadOnlyList<AgentRecalledMemory>> RecallAsync(Workspace workspace, AgentSubject subject, string? about = null, Guid? flowId = null, bool dryRun = false) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemory>().RecallAsync(workspace.OrgId, new AgentMemoryQuery(subject, flowId, about, dryRun), CancellationToken.None));

    private Task<AgentMemoryRequestResult> HandleAsync(Workspace workspace, string message, AgentMemoryPlace? place = null) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemoryRequests>().HandleAsync(workspace.OrgId, workspace.OwnerId, message, place ?? new AgentMemoryPlace(), CancellationToken.None));

    private static AgentSubject House(Workspace workspace) => new(AgentSubjectTypes.Property, workspace.House.Id);

    private async Task<Guid> SupplierAsync(Workspace workspace, string name)
    {
        var (_, supplierOrgId) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        await Factory.WithDbAsync(async db =>
        {
            db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(workspace.OrgId, supplierOrgId));
            (await db.SupplierProfiles.IgnoreQueryFilters().SingleAsync(profile => profile.OrgId == supplierOrgId)).LegalName = name;
            await db.SaveChangesAsync();
        });
        return supplierOrgId;
    }

    [PostgresFact]
    public async Task Memory_FromCreationToDelete_HasTheShapeOfTheContract()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        var created = await ReadAsync(await SayAsync(client, "property", "  Biancheria doppia per ogni soggiorno ", "property", workspace.House.Id), HttpStatusCode.Created);

        Assert.Equal("Biancheria doppia per ogni soggiorno", TextOf(created));
        Assert.Equal(("property", "active", "operator"), (created.GetProperty("scope").GetString(), created.GetProperty("status").GetString(), created.GetProperty("source").GetString()));
        var subject = created.GetProperty("subject");
        Assert.Equal(("property", workspace.House.Id, workspace.House.Name), (subject.GetProperty("type").GetString(), subject.GetProperty("id").GetGuid(), subject.GetProperty("label").GetString()));
        Assert.True(created.GetProperty("byReader").GetBoolean());
        Assert.Empty(created.GetProperty("conflictsWith").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("expiresAt").ValueKind);

        var until = Now.AddDays(40);
        var changed = await ReadAsync(await client.PatchAsJsonAsync($"{Url}/{IdOf(created)}", new { text = "Biancheria tripla in agosto", expiresAt = until }));
        Assert.Equal("Biancheria tripla in agosto", TextOf(changed));
        Assert.Equal(until, changed.GetProperty("expiresAt").GetDateTime(), TimeSpan.FromSeconds(1));
        var textOnly = await ReadAsync(await client.PatchAsJsonAsync($"{Url}/{IdOf(created)}", new { text = "Biancheria tripla sempre" }));
        Assert.NotEqual(JsonValueKind.Null, textOnly.GetProperty("expiresAt").ValueKind);
        var forever = await ReadAsync(await client.PatchAsJsonAsync($"{Url}/{IdOf(created)}", new { expiresAt = (DateTime?)null }));
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("expiresAt").ValueKind);
        Assert.Equal("Biancheria tripla sempre", TextOf(forever));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{IdOf(created)}")).StatusCode);
        Assert.Empty(await ListAsync(client));
        Assert.Empty(await MemoriesAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Memory_InTheDatabase_IsNotReadable()
    {
        var workspace = await SeedAsync();
        await ReadAsync(await SayAsync(Client(workspace.OwnerId), "organization", "La domenica contatta prima Marco Bianchi"), HttpStatusCode.Created);

        await Factory.WithDbAsync(async db =>
        {
            var stored = await db.Database.SqlQuery<string>($"""SELECT "ValueEncrypted" || ' ' || "Key" AS "Value" FROM "AgentMemories" WHERE "OrgId" = {workspace.OrgId}""").SingleAsync();
            Assert.DoesNotContain("Marco", stored, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Bianchi", stored, StringComparison.OrdinalIgnoreCase);
        });
    }

    [PostgresFact]
    public async Task List_WithFilters_FindsByWordAndByTopic()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        await SayAsync(client, "organization", "Le pulizie iniziano dopo le 10:00");
        await SayAsync(client, "property", "Il tavolo rosso sta in cantina", "property", workspace.House.Id);

        Assert.Equal("Le pulizie iniziano dopo le 10:00", TextOf(Assert.Single(await ListAsync(client, "?q=puliz"))));
        Assert.Equal("Le pulizie iniziano dopo le 10:00", TextOf(Assert.Single(await ListAsync(client, "?q=cleaning"))));
        Assert.Equal("Il tavolo rosso sta in cantina", TextOf(Assert.Single(await ListAsync(client, "?q=tavolo%20rosso"))));
        Assert.Single(await ListAsync(client, "?q=trastevere"));
        Assert.Single(await ListAsync(client, "?scope=organization"));
        Assert.Empty(await ListAsync(client, "?status=proposed"));
        Assert.Empty(await ListAsync(client, "?q=piscina"));
        await ProblemAsync(await client.GetAsync($"{Url}?scope=boh"), HttpStatusCode.BadRequest, "agent_filter_invalid");
    }

    [PostgresFact]
    public async Task Memory_OfAnotherOrganization_IsNotFound()
    {
        var (mine, theirs) = (await SeedAsync(), await SeedAsync());
        var id = IdOf(await ReadAsync(await SayAsync(Client(theirs.OwnerId), "organization", "Biancheria doppia"), HttpStatusCode.Created));
        var client = Client(mine.OwnerId);

        Assert.Empty(await ListAsync(client));
        await ProblemAsync(await client.PatchAsJsonAsync($"{Url}/{id}", new { text = "Altro" }), HttpStatusCode.NotFound, "agent_memory_not_found");
        await ProblemAsync(await client.DeleteAsync($"{Url}/{id}"), HttpStatusCode.NotFound, "agent_memory_not_found");
        await ProblemAsync(await client.PostAsync($"{Url}/{id}/confirm", null), HttpStatusCode.NotFound, "agent_memory_not_found");
        await ProblemAsync(await SayAsync(client, "property", "Biancheria doppia", "property", theirs.House.Id), HttpStatusCode.NotFound, "agent_memory_subject_not_found");
        Assert.Single(await MemoriesAsync(theirs.OrgId));
        Assert.Empty(await RecallAsync(mine, new AgentSubject(AgentSubjectTypes.Organization, mine.OrgId)));
    }

    [PostgresFact]
    public async Task Memory_ForAPersonWithOneHouse_IsOnlyOfThatHouse()
    {
        var workspace = await SeedAsync();
        var other = await SeedHouseAsync(workspace.OwnerId, "Casa Monti (TEST)");
        var owner = Client(workspace.OwnerId);
        var ofOther = IdOf(await ReadAsync(await SayAsync(owner, "property", "Biancheria doppia", "property", other.Id), HttpStatusCode.Created));
        await ReadAsync(await SayAsync(owner, "property", "Biancheria doppia", "property", workspace.House.Id), HttpStatusCode.Created);
        await ReadAsync(await SayAsync(owner, "organization", "Le chiavi sono dal portiere"), HttpStatusCode.Created);
        var limited = Client(await LimitedCollaboratorAsync(workspace));

        Assert.Equal(workspace.House.Name, Assert.Single(await ListAsync(limited)).GetProperty("subject").GetProperty("label").GetString());
        await ProblemAsync(await limited.DeleteAsync($"{Url}/{ofOther}"), HttpStatusCode.NotFound, "agent_memory_not_found");
        Assert.False((await SayAsync(limited, "organization", "Le chiavi sono in casa")).IsSuccessStatusCode);
        Assert.False((await SayAsync(limited, "property", "Il parcheggio è dietro", "property", other.Id)).IsSuccessStatusCode);
        await ReadAsync(await SayAsync(limited, "property", "Il parcheggio è dietro", "property", workspace.House.Id), HttpStatusCode.Created);
    }

    [PostgresFact]
    public async Task Memory_ForAHostWithoutATeam_IsOfTheWholeOrganization()
    {
        var hostId = $"auth0|alone-{Guid.NewGuid():N}";
        var house = await Factory.SeedPropertyAsync(hostId);
        var client = Client(hostId);

        await ReadAsync(await SayAsync(client, "organization", "Le chiavi sono dal portiere"), HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "property", "Biancheria doppia", "property", house.Id), HttpStatusCode.Created);

        Assert.Equal(2, (await ListAsync(client)).Count);
    }

    private async Task<string> LimitedCollaboratorAsync(Workspace workspace)
    {
        var userId = await MemberAsync(workspace, OrgRole.Collaborator);
        await Factory.WithDbAsync(async db =>
        {
            var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(member => member.UserId == userId);
            member.PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = userId, PropertyId = workspace.House.Id });
            await db.SaveChangesAsync();
        });
        return userId;
    }

    [PostgresTheory]
    [InlineData("Il codice della cassetta è 4821")]
    [InlineData("Marco risponde al 333 1234567")]
    [InlineData("L'ospite è allergico alle noci")]
    public async Task Create_WithForbiddenData_IsRefusedAndNotWritten(string text)
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        var response = await SayAsync(client, "organization", text);

        await ProblemAsync(response, HttpStatusCode.UnprocessableEntity, "agent_memory_forbidden");
        Assert.DoesNotContain(text, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await MemoriesAsync(workspace.OrgId));

        var id = IdOf(await ReadAsync(await SayAsync(client, "organization", "Le chiavi sono dal portiere"), HttpStatusCode.Created));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PatchAsJsonAsync($"{Url}/{id}", new { text })).StatusCode);
        Assert.Equal("Le chiavi sono dal portiere", TextOf(Assert.Single(await ListAsync(client))));
    }

    [PostgresFact]
    public async Task Create_TheOppositeOfAnotherMemory_WaitsForAChoice()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var first = IdOf(await ReadAsync(await SayAsync(client, "organization", "Le pulizie iniziano alle 10:00"), HttpStatusCode.Created));

        var second = await ReadAsync(await SayAsync(client, "organization", "Le pulizie iniziano alle 12:00"), HttpStatusCode.Created);

        Assert.Equal("proposed", second.GetProperty("status").GetString());
        Assert.Equal(first, Assert.Single(second.GetProperty("conflictsWith").EnumerateArray()).GetGuid());
        var recalled = Assert.Single(await RecallAsync(workspace, House(workspace), "Prenota le pulizie"));
        Assert.True(recalled.Contradicted);
        Assert.Equal("Le pulizie iniziano alle 10:00", recalled.Value.Text);

        var confirmed = await ReadAsync(await client.PostAsync($"{Url}/{IdOf(second)}/confirm", null));
        Assert.Equal("active", confirmed.GetProperty("status").GetString());
        Assert.Empty(confirmed.GetProperty("conflictsWith").EnumerateArray());
        Assert.Equal("Le pulizie iniziano alle 12:00", TextOf(Assert.Single(await ListAsync(client))));
        await ProblemAsync(await client.PostAsync($"{Url}/{IdOf(second)}/reject", null), HttpStatusCode.Conflict, "agent_memory_already_decided");
    }

    [PostgresFact]
    public async Task Create_TheSameThingAgain_IsOneMemory()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        await SayAsync(client, "organization", "La domenica contatta prima Marco");
        var again = await ReadAsync(await SayAsync(client, "organization", "Contattare prima Marco la domenica"), HttpStatusCode.Created);

        Assert.Equal(TextOf(again), TextOf(Assert.Single(await ListAsync(client))));
    }

    [PostgresFact]
    public async Task Create_SomethingTheSettingsAlreadySay_SendsThere()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(db => db.Properties.IgnoreQueryFilters().Where(property => property.Id == workspace.House.Id).ExecuteUpdateAsync(set => set.SetProperty(property => property.CheckOutBy, new TimeOnly(10, 0))));
        var client = Client(workspace.OwnerId);

        await ProblemAsync(await SayAsync(client, "property", "Il check-out è alle 10:00", "property", workspace.House.Id), HttpStatusCode.UnprocessableEntity, "agent_memory_in_settings");

        var different = await ReadAsync(await SayAsync(client, "property", "Il check-out è alle 11:00", "property", workspace.House.Id), HttpStatusCode.Created);
        Assert.Equal("proposed", different.GetProperty("status").GetString());
        Assert.Equal("10:00", different.GetProperty("setting").GetProperty("current").GetString());
        Assert.StartsWith("/", different.GetProperty("setting").GetProperty("url").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.PostAsync($"{Url}/{IdOf(different)}/confirm", null), HttpStatusCode.UnprocessableEntity, "agent_memory_in_settings");
    }

    [PostgresFact]
    public async Task Propose_AHabit_IsShownAfterThreeCasesAndNeverAgainAfterANo()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        Task<Guid?> SeenAsync(int cases) => InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemory>().ProposeAsync(
            workspace.OrgId,
            new AgentMemoryObservation(
                AgentMemoryScope.Property, AgentMemorySubjectTypes.Property, workspace.House.Id, AgentMemoryKey.Noticed([AgentMemoryVocabulary.CheckOut], "11:00"),
                AgentMemoryValue.Noticed(AgentMemoryCodes.CheckOutTime, new Dictionary<string, string> { ["time"] = "11:00", ["cases"] = $"{cases}" }), cases),
            CancellationToken.None));

        Assert.NotNull(await SeenAsync(2));
        Assert.Empty(await ListAsync(client));
        var id = await SeenAsync(3);
        var shown = Assert.Single(await ListAsync(client));
        Assert.Equal((id, "proposed", "A Casa Trastevere (TEST) il check-out è alle 11:00"), (IdOf(shown), shown.GetProperty("status").GetString(), TextOf(shown)));
        Assert.NotEqual("operator", shown.GetProperty("source").GetString());
        Assert.Empty(await RecallAsync(workspace, House(workspace), "check-out", dryRun: true));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"{Url}/{id}/reject", null)).StatusCode);
        Assert.Null(await SeenAsync(9));
        Assert.Empty(await ListAsync(client));
        var kept = Assert.Single(await MemoriesAsync(workspace.OrgId));
        Assert.Equal(AgentMemoryStatus.Rejected, kept.Status);
        Assert.DoesNotContain("11:00", kept.Value, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Propose_AHabitThePersonConfirms_IsUsedByTheAgents()
    {
        var workspace = await SeedAsync();
        var supplier = await SupplierAsync(workspace, "Anna (TEST)");
        using var client = Client(workspace.OwnerId);
        var id = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemory>().ProposeAsync(
            workspace.OrgId,
            new AgentMemoryObservation(
                AgentMemoryScope.Supplier, AgentMemorySubjectTypes.Supplier, supplier, AgentMemoryKey.Noticed(["mon", AgentMemoryVocabulary.Work], AgentMemoryKey.No),
                AgentMemoryValue.Noticed(AgentMemoryCodes.SupplierDayOff, new Dictionary<string, string> { ["day"] = "mon", ["cases"] = "4", ["total"] = "4" }), 4),
            CancellationToken.None));
        Assert.Empty(await RecallAsync(workspace, House(workspace)));

        var confirmed = await ReadAsync(await client.PostAsync($"{Url}/{id}/confirm", null));

        Assert.Equal("active", confirmed.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, confirmed.GetProperty("recheckAt").ValueKind);
        Assert.Equal(AgentMemoryTrust.Confirmed, Assert.Single(await RecallAsync(workspace, House(workspace), "Prenota le pulizie di lunedì")).Trust);
        var opposite = await ReadAsync(await SayAsync(client, "supplier", "Anna lavora il lunedì", "supplier", supplier), HttpStatusCode.Created);
        Assert.Equal("proposed", opposite.GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task Recall_ForAStep_PutsTheCloserFirstAndStopsAtTwenty()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var other = await SeedHouseAsync(workspace.OwnerId, "Casa Monti (TEST)");
        for (var index = 0; index < 23; index++)
            await ReadAsync(await SayAsync(client, "organization", $"Oggetto numero {1000 + index} sta in magazzino"), HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "organization", "Le pulizie iniziano alle 10:00"), HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "property", "Le pulizie iniziano alle 12:00", "property", workspace.House.Id), HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "property", "Le pulizie iniziano alle 15:00", "property", other.Id), HttpStatusCode.Created);

        var recalled = await RecallAsync(workspace, House(workspace), "Prenota le pulizie");

        Assert.Equal(AgentMemoryRules.MaxPerStep, recalled.Count);
        Assert.Equal("Le pulizie iniziano alle 12:00", recalled[0].Value.Text);
        Assert.DoesNotContain(recalled, memory => memory.Value.Text is "Le pulizie iniziano alle 10:00" or "Le pulizie iniziano alle 15:00");
        var used = (await MemoriesAsync(workspace.OrgId)).Where(memory => memory.LastUsedAt is not null).Select(memory => memory.Id);
        Assert.Equal(recalled.Select(memory => memory.Id).Order(), used.Order());
    }

    [PostgresFact]
    public async Task Recall_InARunningFlow_ReachesTheModelAsData()
    {
        var workspace = await SeedAsync();
        await ReadAsync(await SayAsync(Client(workspace.OwnerId), "property", "Le chiavi sono dal portiere", "property", workspace.House.Id), HttpStatusCode.Created);
        var booking = await Factory.SeedBookingAsync(workspace.House, Now.AddDays(3));
        var flowId = await ActiveFlowAsync(workspace, "beforeCheckin");

        await InOrgAsync(workspace.OrgId, async services =>
        {
            var start = await services.GetRequiredService<IAgentRunStarter>().StartAsync(
                new AgentRunRequest(workspace.OrgId, flowId, new AgentSubject(AgentSubjectTypes.Booking, booking.Id), AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"), CancellationToken.None);
            for (var tick = 0; tick < 10 && Factory.Model.Requests.All(request => request.OrgId != workspace.OrgId); tick++)
                await services.GetRequiredService<IAgentRunEngine>().TickAsync(start.Run!.Id, CancellationToken.None);
        });

        var told = Factory.Model.Requests.First(request => request.OrgId == workspace.OrgId);
        Assert.Contains("Le chiavi sono dal portiere", told.Messages[0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Le chiavi sono dal portiere", told.System, StringComparison.Ordinal);
        Assert.NotNull(Assert.Single(await MemoriesAsync(workspace.OrgId)).LastUsedAt);
        Assert.Equal(Now, Assert.Single(await ListAsync(Client(workspace.OwnerId))).GetProperty("lastUsedAt").GetDateTime(), TimeSpan.FromSeconds(1));
    }

    [PostgresFact]
    public async Task Recall_InATrial_LeavesNoTrace()
    {
        var workspace = await SeedAsync();
        await SayAsync(Client(workspace.OwnerId), "organization", "Le chiavi sono dal portiere");

        Assert.Single(await RecallAsync(workspace, House(workspace), dryRun: true));
        Assert.Null(Assert.Single(await MemoriesAsync(workspace.OrgId)).LastUsedAt);
        Assert.Equal(JsonValueKind.Null, Assert.Single(await ListAsync(Client(workspace.OwnerId))).GetProperty("lastUsedAt").ValueKind);
    }

    [PostgresFact]
    public async Task Recall_OfAnExpiredMemory_IsEmpty()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        await ReadAsync(await SayAsync(client, "organization", "In questi giorni il parcheggio è chiuso", expiresAt: Now.AddDays(2)), HttpStatusCode.Created);
        await ProblemAsync(await SayAsync(client, "organization", "La piscina è chiusa", expiresAt: Now.AddDays(-1)), HttpStatusCode.UnprocessableEntity, "agent_memory_expiry_invalid");
        Assert.Single(await RecallAsync(workspace, House(workspace)));

        Factory.Clock.Advance(TimeSpan.FromDays(3));

        Assert.Empty(await RecallAsync(workspace, House(workspace)));
        Assert.Empty(await ListAsync(client));
    }

    [PostgresFact]
    public async Task Remember_InAChat_FindsWhatTheSentenceIsAbout()
    {
        var workspace = await SeedAsync();
        var other = await SeedHouseAsync(workspace.OwnerId, "Casa Monti (TEST)");
        var supplier = await SupplierAsync(workspace, "Marco Pulizie (TEST)");

        var house = await HandleAsync(workspace, "Ricordati che a Casa Monti il parcheggio è dietro");
        Assert.Equal((AgentMemoryRequestOutcome.Saved, AgentMemoryScope.Property, other.Id), (house.Outcome, house.Memory!.Scope, house.Memory.Subject!.Id));
        var person = await HandleAsync(workspace, "Ricorda che Marco Pulizie non lavora il lunedì");
        Assert.Equal((AgentMemoryRequestOutcome.Saved, AgentMemoryScope.Supplier, supplier), (person.Outcome, person.Memory!.Scope, person.Memory.Subject!.Id));
        Assert.NotNull(person.Memory.ExpiresAt);
        var here = await HandleAsync(workspace, "Ricordati che serve biancheria doppia", new AgentMemoryPlace(workspace.House.Id));
        Assert.Equal((AgentMemoryScope.Property, workspace.House.Id), (here.Memory!.Scope, here.Memory.Subject!.Id));
        var everywhere = await HandleAsync(workspace, "Ricordati che in tutte le case le chiavi sono nella cassetta", new AgentMemoryPlace(workspace.House.Id));
        Assert.Equal((AgentMemoryRequestOutcome.Saved, AgentMemoryScope.Organization), (everywhere.Outcome, everywhere.Memory!.Scope));

        var both = await HandleAsync(workspace, "Ricordati che Casa Monti e Casa Trastevere hanno la stessa caldaia");
        Assert.Equal((AgentMemoryRequestOutcome.AskWhich, 2), (both.Outcome, both.Choices.Count));
        var chosen = await HandleAsync(workspace, "Ricordati che Casa Monti e Casa Trastevere hanno la stessa caldaia", new AgentMemoryPlace(Chosen: both.Choices[0]));
        Assert.Equal((AgentMemoryRequestOutcome.Saved, both.Choices[0].Id), (chosen.Outcome, chosen.Memory!.Subject!.Id));

        var forbidden = await HandleAsync(workspace, "Ricordati che il codice della porta è 4821");
        Assert.Equal((AgentMemoryRequestOutcome.Refused, "agent_memory_forbidden"), (forbidden.Outcome, forbidden.Code));
        Assert.Equal(AgentMemoryRequestOutcome.NotARequest, (await HandleAsync(workspace, "Quante prenotazioni ho domani?")).Outcome);
        Assert.Equal(5, (await MemoriesAsync(workspace.OrgId)).Count);
    }

    [PostgresFact]
    public async Task Memory_TurnedOffByTheOrganization_WritesAndRecallsNothing()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var id = IdOf(await ReadAsync(await SayAsync(client, "organization", "Le chiavi sono dal portiere"), HttpStatusCode.Created));
        await SettingsAsync(workspace.OrgId, memory: false);

        await ProblemAsync(await SayAsync(client, "organization", "Biancheria doppia"), HttpStatusCode.UnprocessableEntity, "agent_memory_off");
        await ProblemAsync(await client.PatchAsJsonAsync($"{Url}/{id}", new { text = "Altro" }), HttpStatusCode.UnprocessableEntity, "agent_memory_off");
        Assert.Equal(AgentMemoryRequestOutcome.Off, (await HandleAsync(workspace, "Ricordati che serve biancheria doppia")).Outcome);
        Assert.Empty(await RecallAsync(workspace, House(workspace)));

        Assert.Single(await ListAsync(client));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{id}")).StatusCode);
        Assert.Empty(await MemoriesAsync(workspace.OrgId));
    }
}
