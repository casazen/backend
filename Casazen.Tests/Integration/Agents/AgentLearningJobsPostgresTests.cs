using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentLearningJobsPostgresTests(AgentLearningFactory factory) : AgentLearningTestBase(factory), IClassFixture<AgentLearningFactory>
{
    private async Task LearnAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentLearningJob>().ExecuteAsync(CancellationToken.None);
    }

    private async Task CleanAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentLearningRetentionJob>().ExecuteAsync(CancellationToken.None);
    }

    private async Task<List<JsonElement>> ListAsync(Workspace workspace)
    {
        using var client = Client(workspace.OwnerId);
        return [.. (await ReadAsync(await client.GetAsync("/api/agents/memory"))).EnumerateArray()];
    }

    private async Task StaysAsync(Workspace workspace, int count, string arrival, string? question)
    {
        for (var index = 0; index < count; index++)
        {
            var booking = await Factory.SeedBookingAsync(workspace.House, Now.AddDays(-20 - (index * 4)), booking => booking.ExpectedArrivalTime = arrival);
            if (question is null)
                continue;

            await Factory.WithDbAsync(async db =>
            {
                var thread = new GuestThread { OrgId = workspace.OrgId, PropertyId = workspace.House.Id, BookingId = booking.Id, CreatedAt = Now, LastMessageAt = Now };
                db.GuestThreads.Add(thread);
                db.GuestMessages.Add(new GuestMessage { OrgId = workspace.OrgId, ThreadId = thread.Id, Sender = GuestMessageSender.Guest, Text = question, CreatedAt = Now });
                db.GuestMessages.Add(new GuestMessage { OrgId = workspace.OrgId, ThreadId = thread.Id, Sender = GuestMessageSender.Guest, Text = question, CreatedAt = Now });
                await db.SaveChangesAsync();
            });
        }
    }

    [PostgresFact]
    public async Task GuestRequests_AreCountedByContextWithoutTextsAndNames()
    {
        var workspace = await SeedAsync();
        await StaysAsync(workspace, 12, "22:30", "Sono Anna Verdi, possiamo fare il self check-in?");
        await StaysAsync(workspace, 12, "15:00", null);

        await LearnAsync();
        await LearnAsync();

        var shown = Assert.Single(await ListAsync(workspace));
        Assert.Equal(("guestRequests", "active"), (shown.GetProperty("scope").GetString(), shown.GetProperty("status").GetString()));
        Assert.Equal("10 ospiti su 10 che arrivano dopo le 21 chiedono il self check-in", shown.GetProperty("text").GetString());
        Assert.Equal("12 richieste in 12 mesi", shown.GetProperty("source").GetString());
        var rows = await MemoriesAsync(workspace.OrgId);
        Assert.All(rows, row =>
        {
            Assert.DoesNotContain("Anna", row.Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("possiamo", row.Value, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(24, rows.Where(row => row.SourceReference == AgentMemoryRules.CountsReference).Sum(row => GuestRequestCounts.FromStored(row.Value).Cells.Sum(cell => cell.Stays)));
    }

    [PostgresFact]
    public async Task GuestRequests_OfAFewGuests_SayNothing()
    {
        var workspace = await SeedAsync();
        await StaysAsync(workspace, 6, "22:30", "Possiamo fare il self check-in?");

        await LearnAsync();

        Assert.Empty(await ListAsync(workspace));
    }

    [PostgresFact]
    public async Task GuestRequests_RemovedByAPerson_DoNotComeBack()
    {
        var workspace = await SeedAsync();
        await StaysAsync(workspace, 11, "22:30", "C'è un parcheggio?");
        await LearnAsync();
        using var client = Client(workspace.OwnerId);
        var id = Assert.Single(await ListAsync(workspace)).GetProperty("id").GetGuid();

        Assert.True((await client.DeleteAsync($"/api/agents/memory/{id}")).IsSuccessStatusCode);
        await LearnAsync();

        Assert.Empty(await ListAsync(workspace));
    }

    [PostgresFact]
    public async Task Habit_OfASupplierWhoRefusesTheSameDay_IsProposed()
    {
        var world = await ServiceRequestWorlds.SeedAsync(Factory);
        var workspace = new Workspace(world.HostOrgId, world.HostUserId, new Property { Id = world.PropertyId });
        var monday = RomeCalendar.DateInRome(Now);
        while (monday.DayOfWeek != DayOfWeek.Monday)
            monday = monday.AddDays(-1);
        await Factory.WithDbAsync(async db =>
        {
            ServiceRequest Asked(DateOnly day, ServiceRequestStatus status) => new()
            {
                OrgId = world.HostOrgId,
                PropertyId = world.PropertyId,
                SupplierOrgId = world.SupplierOrgId,
                Category = "cleaning",
                Status = status,
                ScheduledStartUtc = RomeCalendar.StartOfDayUtc(day).AddHours(9),
                ScheduledEndUtc = RomeCalendar.StartOfDayUtc(day).AddHours(11),
            };
            for (var week = 0; week < 3; week++)
            {
                db.ServiceRequests.Add(Asked(monday.AddDays(-7 * week), ServiceRequestStatus.Rifiutato));
                db.ServiceRequests.Add(Asked(monday.AddDays(-7 * week).AddDays(-3), ServiceRequestStatus.PresoInCarico));
            }

            await db.SaveChangesAsync();
        });

        await LearnAsync();

        var habit = Assert.Single(await ListAsync(workspace));
        Assert.Equal(("supplier", "proposed"), (habit.GetProperty("scope").GetString(), habit.GetProperty("status").GetString()));
        Assert.EndsWith("non lavora il lunedì", habit.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("Ha rifiutato 3 lunedì su 3", habit.GetProperty("source").GetString());
    }

    [PostgresFact]
    public async Task Habit_OfACheckOutTimeAgreedAgainAndAgain_IsProposed()
    {
        var workspace = await SeedAsync();
        for (var index = 0; index < 3; index++)
        {
            var booking = await Factory.SeedBookingAsync(workspace.House, Now.AddDays(-10 - (index * 5)));
            await Factory.WithDbAsync(async db =>
            {
                db.GuestHostExtraOrders.Add(new GuestHostExtraOrder
                {
                    OrgId = workspace.OrgId,
                    BookingId = booking.Id,
                    ExtraId = Guid.NewGuid(),
                    Name = "Check-out tardi (TEST)",
                    Currency = "EUR",
                    CreatedAt = Now.AddDays(-5),
                    Status = GuestHostExtraStatus.Paid,
                    AgreedCalendar = GuestHostExtraCalendar.LateCheckOut,
                    AgreedTime = new TimeOnly(12, 0),
                });
                await db.SaveChangesAsync();
            });
        }

        await LearnAsync();

        Assert.Equal("A Casa Trastevere (TEST) il check-out è alle 12:00", Assert.Single(await ListAsync(workspace)).GetProperty("text").GetString());
    }

    [PostgresFact]
    public async Task Retention_DeletesActionsAfterNinetyDaysAlsoWithTheSuggestionsOff()
    {
        var workspace = await SeedAsync();
        await SettingsAsync(workspace.OrgId, suggestions: false);
        OperatorAction Done(int daysAgo) => new() { OrgId = workspace.OrgId, UserId = workspace.OwnerId, ActionCode = OperatorActionCodes.MessageSend, SubjectType = AgentSubjectTypes.Booking, OccurredAt = Now.AddDays(-daysAgo) };
        await Factory.WithDbAsync(async db =>
        {
            db.OperatorActions.AddRange(Done(91), Done(89));
            db.AgentRequests.AddRange(
                new AgentRequest { OrgId = workspace.OrgId, UserId = workspace.OwnerId, Text = "Scaduta", Status = AgentRequestStatus.Asking, CreatedAt = Now, UpdatedAt = Now, ExpiresAt = Now.AddDays(-1) },
                new AgentRequest { OrgId = workspace.OrgId, UserId = workspace.OwnerId, Text = "Aperta", Status = AgentRequestStatus.Asking, CreatedAt = Now, UpdatedAt = Now, ExpiresAt = Now.AddDays(1) });
            await db.SaveChangesAsync();
        });

        await CleanAsync();

        Assert.Equal(Now.AddDays(-89), Assert.Single(await ActionsAsync(workspace.OrgId)).OccurredAt, TimeSpan.FromSeconds(1));
        await Factory.WithDbAsync(async db => Assert.Equal("Aperta", (await db.AgentRequests.IgnoreQueryFilters().SingleAsync(request => request.OrgId == workspace.OrgId)).Text));
    }

    // A request that ended keeps the words of who wrote it, often with the name and the contacts of a guest: it goes like the others.
    [PostgresTheory]
    [InlineData(AgentRequestStatus.Done)]
    [InlineData(AgentRequestStatus.NotPossible)]
    [InlineData(AgentRequestStatus.Ready)]
    public async Task Retention_DeletesEveryRequestThatExpired(AgentRequestStatus status)
    {
        var workspace = await SeedAsync();
        AgentRequest Asked(int expiresIn) => new()
        {
            OrgId = workspace.OrgId,
            UserId = workspace.OwnerId,
            Text = "Prenota per Anna Prova",
            Status = status,
            CreatedAt = Now.AddDays(-8),
            UpdatedAt = Now.AddDays(-8),
            ExpiresAt = Now.AddDays(expiresIn),
        };
        AgentToolExecution Write(AgentRequest request) => new()
        {
            OrgId = workspace.OrgId,
            Key = AgentRequestAction.KeyOf(request.Id, 1),
            Tool = "bookings.create",
            Outcome = AgentStepOutcome.Ok,
            StartedAt = Now.AddDays(-8),
            ResultJson = """{"output":{"guest":"Anna Prova"}}""",
        };
        var (expired, open) = (Asked(-1), Asked(1));
        await Factory.WithDbAsync(async db =>
        {
            db.AgentRequests.AddRange(expired, open);
            db.AgentToolExecutions.AddRange(Write(expired), Write(open));
            await db.SaveChangesAsync();
        });

        await CleanAsync();

        await Factory.WithDbAsync(async db =>
        {
            Assert.Equal(open.Id, (await db.AgentRequests.IgnoreQueryFilters().SingleAsync(request => request.OrgId == workspace.OrgId)).Id);
            var writes = await db.AgentToolExecutions.IgnoreQueryFilters().Where(write => write.OrgId == workspace.OrgId).ToDictionaryAsync(write => write.Key);
            Assert.Null(writes[AgentRequestAction.KeyOf(expired.Id, 1)].ResultJson);
            Assert.NotNull(writes[AgentRequestAction.KeyOf(open.Id, 1)].ResultJson);
        });
    }

    [PostgresFact]
    public async Task Retention_AsksAgainAboutPeopleAndDeletesWhatIsOver()
    {
        var workspace = await SeedAsync();
        using var client = Client(workspace.OwnerId);
        var member = await MemberIdAsync(workspace.OwnerId);
        var person = (await ReadAsync(await SayAsync(client, "person", "Non lavora il lunedì", "member", member), System.Net.HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ReadAsync(await SayAsync(client, "organization", "Il parcheggio è chiuso", expiresAt: Now.AddDays(10)), System.Net.HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "property", "Biancheria doppia", "property", workspace.House.Id), System.Net.HttpStatusCode.Created);

        Factory.Clock.Advance(TimeSpan.FromDays(AgentMemoryRules.RecheckDays + 1));
        await CleanAsync();

        var rows = await MemoriesAsync(workspace.OrgId);
        Assert.Equal(2, rows.Count);
        Assert.Equal((AgentMemoryStatus.Proposed, AgentMemoryRules.RecheckReference), (rows.Single(row => row.Id == person).Status, rows.Single(row => row.Id == person).SourceReference));
        Assert.Contains(await ListAsync(workspace), memory => memory.GetProperty("id").GetGuid() == person && memory.GetProperty("status").GetString() == "proposed");

        await ReadAsync(await client.PostAsync($"/api/agents/memory/{person}/confirm", null));
        await CleanAsync();
        Assert.Equal(AgentMemoryStatus.Active, (await MemoriesAsync(workspace.OrgId)).Single(row => row.Id == person).Status);

        await Factory.WithDbAsync(db => db.AgentMemories.IgnoreQueryFilters().Where(row => row.Id == person).ExecuteUpdateAsync(set => set.SetProperty(row => row.SubjectId, Guid.NewGuid())));
        await CleanAsync();
        Assert.Equal(AgentMemoryScope.Property, Assert.Single(await MemoriesAsync(workspace.OrgId)).Scope);
    }

    private async Task<Guid> MemberIdAsync(string userId)
    {
        var id = Guid.Empty;
        await Factory.WithDbAsync(async db => id = (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(member => member.UserId == userId)).Id);
        return id;
    }

    [PostgresFact]
    public async Task Member_WhoLeaves_TakesTheirActionsSuggestionsAndMemoriesAway()
    {
        var workspace = await SeedAsync();
        var colleague = await MemberAsync(workspace);
        using (var client = Client(colleague))
            await ReadAsync(await SayAsync(client, "property", "Biancheria doppia", "property", workspace.House.Id), System.Net.HttpStatusCode.Created);
        using (var client = Client(workspace.OwnerId))
            await ReadAsync(await SayAsync(client, "person", "Non lavora il lunedì", "member", await MemberIdAsync(colleague)), System.Net.HttpStatusCode.Created);
        await Factory.WithDbAsync(async db =>
        {
            foreach (var userId in new[] { colleague, workspace.OwnerId })
            {
                db.OperatorActions.Add(new OperatorAction { OrgId = workspace.OrgId, UserId = userId, ActionCode = OperatorActionCodes.MessageSend, SubjectType = AgentSubjectTypes.Booking, OccurredAt = Now });
                db.AutomationSuggestions.Add(new AutomationSuggestion { OrgId = workspace.OrgId, UserId = userId, Signature = new string('a', 64), ActionCode = OperatorActionCodes.MessageSend, CreatedAt = Now, UpdatedAt = Now });
            }

            await db.SaveChangesAsync();
        });

        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IOrgMembershipService>().RemoveAsync(colleague));

        Assert.Equal(workspace.OwnerId, Assert.Single(await ActionsAsync(workspace.OrgId)).UserId);
        Assert.Equal(workspace.OwnerId, Assert.Single(await SuggestionsAsync(workspace.OrgId)).UserId);
        var kept = Assert.Single(await MemoriesAsync(workspace.OrgId));
        Assert.Equal((AgentMemoryScope.Property, null), (kept.Scope, kept.CreatedByUserId));
    }

    [PostgresFact]
    public async Task Guest_WhoIsErased_LeavesNoMemory()
    {
        var workspace = await SeedAsync();
        var booking = await Factory.SeedBookingAsync(workspace.House, Now.AddDays(-3));
        using var client = Client(workspace.OwnerId);
        await ReadAsync(await SayAsync(client, "person", "Preferisce la stanza silenziosa", "guest", booking.GuestId), System.Net.HttpStatusCode.Created);
        await ReadAsync(await SayAsync(client, "property", "Le lenzuola di ricambio sono nell'armadio del corridoio", "property", workspace.House.Id), System.Net.HttpStatusCode.Created);
        // A name nobody recognised as one when the memory was written: it speaks of the house, and names the guest.
        await Factory.WithDbAsync(async db =>
        {
            var guest = await db.Guests.IgnoreQueryFilters().SingleAsync(row => row.Id == booking.GuestId);
            db.AgentMemories.Add(new AgentMemory
            {
                OrgId = workspace.OrgId,
                Scope = AgentMemoryScope.Property,
                SubjectType = "property",
                SubjectId = workspace.House.Id,
                PropertyId = workspace.House.Id,
                Key = $"nota-{Guid.NewGuid():N}",
                Value = AgentMemoryValue.Of($"A {guest.FirstName} {guest.LastName} lasciare sempre il parcheggio interno").ToJson(),
                Source = AgentMemorySource.Operator,
                Trust = AgentMemoryTrust.Explicit,
                Status = AgentMemoryStatus.Active,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        });

        await InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            await ActivatorUtilities.CreateInstance<GuestDataEraser>(services).AnonymizeAsync(await db.Guests.SingleAsync(guest => guest.Id == booking.GuestId), Now, CancellationToken.None);
            await db.SaveChangesAsync();
        });

        Assert.Equal("Le lenzuola di ricambio sono nell'armadio del corridoio", AgentMemoryValue.FromStored(Assert.Single(await MemoriesAsync(workspace.OrgId)).Value).Text);
    }
}
