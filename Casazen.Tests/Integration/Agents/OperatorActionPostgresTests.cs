using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Agents.Support;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class OperatorActionPostgresTests(AgentLearningFactory factory) : AgentLearningTestBase(factory), IClassFixture<AgentLearningFactory>
{
    private DateOnly Today => RomeCalendar.DateInRome(Now);

    private Task SaveAsPersonAsync(string userId, Func<AppDbContext, Task> change) =>
        AsPersonAsync(userId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            await change(db);
            await db.SaveChangesAsync();
        });

    private async Task<GuestThread> ThreadAsync(Workspace workspace, string? expectedArrival, int daysToArrival = 1)
    {
        var booking = await Factory.SeedBookingAsync(workspace.House, Now.AddDays(daysToArrival), booking => (booking.Source, booking.ExpectedArrivalTime) = (BookingSource.Direct, expectedArrival));
        var thread = new GuestThread { OrgId = workspace.OrgId, PropertyId = workspace.House.Id, BookingId = booking.Id, CreatedAt = Now, LastMessageAt = Now };
        await Factory.WithDbAsync(async db =>
        {
            db.GuestThreads.Add(thread);
            await db.SaveChangesAsync();
        });
        return thread;
    }

    private GuestMessage Message(GuestThread thread, string author, Guid? template = null, MessageOrigin origin = MessageOrigin.Person) => new()
    {
        OrgId = thread.OrgId,
        ThreadId = thread.Id,
        Sender = GuestMessageSender.Host,
        Text = "Ecco le istruzioni per Anna Verdi (TEST)",
        AuthorUserId = author,
        TemplateId = template,
        Origin = origin,
        CreatedAt = Now,
    };

    private CalendarBlock Block(Workspace workspace, int inDays = 2) => new()
    {
        OrgId = workspace.OrgId,
        PropertyId = workspace.House.Id,
        Source = CalendarBlockSource.Manual,
        ManualReason = CalendarBlockReason.Maintenance,
        StartUtc = RomeCalendar.StartOfDayUtc(Today.AddDays(inDays)),
        EndUtc = RomeCalendar.StartOfDayUtc(Today.AddDays(inDays + 1)),
        Summary = "Perdita in bagno (TEST)",
    };

    [PostgresFact]
    public async Task Message_ToAGuestWhoArrivesLate_IsWrittenAsCodesOnly()
    {
        var workspace = await SeedAsync();
        var thread = await ThreadAsync(workspace, "22:30");
        using var client = Client(workspace.OwnerId);
        await WriteAsync(client, thread, "La cassetta è accanto alla porta (TEST)");

        var action = Assert.Single(await ActionsAsync(workspace.OrgId));
        Assert.Equal((OperatorActionCodes.MessageSend, AgentSubjectTypes.Booking, workspace.OwnerId), (action.ActionCode, action.SubjectType, action.UserId));
        Assert.Equal((workspace.House.Id, "arrival-1d"), (action.PropertyId, action.Moment));
        Assert.Equal($"{OperatorActionConditions.ChoiceByHand} {OperatorActionConditions.LateArrival}", action.Conditions);

        // The second message of the same conversation is the same action.
        await WriteAsync(client, thread, "Buon viaggio (TEST)");
        Assert.Single(await ActionsAsync(workspace.OrgId));
    }

    private static async Task WriteAsync(HttpClient client, GuestThread thread, string text)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/bookings/{thread.BookingId}/messages") { Content = JsonContent.Create(new { text }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var sent = await client.SendAsync(request);
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Message_WithATemplateChosenAMomentLater_KeepsTheTemplate()
    {
        var workspace = await SeedAsync();
        var thread = await ThreadAsync(workspace, "18:00");
        var template = Guid.NewGuid();

        await SaveAsPersonAsync(workspace.OwnerId, async db =>
        {
            var message = Message(thread, workspace.OwnerId);
            db.GuestMessages.Add(message);
            await db.SaveChangesAsync();
            message.TemplateId = template;
        });

        Assert.Equal($"{OperatorActionConditions.ChoiceTemplate}{template:N}", Assert.Single(await ActionsAsync(workspace.OrgId)).Conditions);
    }

    [PostgresFact]
    public async Task Message_WrittenByARuleOrByTheAi_IsNotAnActionOfThePerson()
    {
        var workspace = await SeedAsync();
        var thread = await ThreadAsync(workspace, "22:30");

        await SaveAsPersonAsync(workspace.OwnerId, db =>
        {
            foreach (var origin in Enum.GetValues<MessageOrigin>().Where(origin => origin != MessageOrigin.Person))
                db.GuestMessages.Add(Message(thread, workspace.OwnerId, origin: origin));
            return Task.CompletedTask;
        });

        Assert.Empty(await ActionsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Block_OfSomeDates_IsWrittenWithItsReasonAndDay()
    {
        var workspace = await SeedAsync();
        using var client = Client(workspace.OwnerId);
        var start = Today.AddDays(2);

        var response = await client.PostAsJsonAsync($"/api/properties/{workspace.House.Id}/blocks", new { startDate = $"{start:yyyy-MM-dd}", endDate = $"{start.AddDays(1):yyyy-MM-dd}", reason = "Maintenance", note = "Perdita in bagno (TEST)" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var action = Assert.Single(await ActionsAsync(workspace.OrgId));
        Assert.Equal((OperatorActionCodes.CalendarBlock, "night-2d"), (action.ActionCode, action.Moment));
        Assert.Equal($"{OperatorActionConditions.DayOf(start.DayOfWeek)} reason.maintenance", action.Conditions);
        Factory.BackgroundJobClientMock.Verify(
            jobs => jobs.Create(It.Is<Job>(job => job.Type == typeof(AutomationSuggestionJob) && job.Args.Contains(workspace.OwnerId) && job.Args.Contains(OperatorActionCodes.CalendarBlock)), It.IsAny<IState>()), Times.Once);
    }

    [PostgresFact]
    public async Task Action_WhoseChangeIsNotSaved_LeavesNothing()
    {
        var workspace = await SeedAsync();

        await AsPersonAsync(workspace.OwnerId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                db.CalendarBlocks.Add(Block(workspace));
                await db.SaveChangesAsync();
                Assert.Equal(1, await db.OperatorActions.CountAsync());
                await transaction.RollbackAsync();
            }

            db.ChangeTracker.Clear();
            var refused = Block(workspace);
            refused.PropertyId = Guid.NewGuid();
            db.CalendarBlocks.Add(refused);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.Entry(refused).State = EntityState.Detached;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await ActionsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Action_OfAJobOrOfAnAgent_IsNotWritten()
    {
        var workspace = await SeedAsync();

        await InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            db.CalendarBlocks.Add(Block(workspace));
            await db.SaveChangesAsync();
        });
        using (AgentRunScope.Enter(Guid.NewGuid()))
        {
            await SaveAsPersonAsync(workspace.OwnerId, db =>
            {
                db.CalendarBlocks.Add(Block(workspace, inDays: 6));
                return Task.CompletedTask;
            });
        }

        Assert.Empty(await ActionsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Cleaning_AskedToASupplier_IsARequestAndAChoice()
    {
        var world = await ServiceRequestWorlds.SeedAsync(Factory);
        var start = ServiceRequestWorlds.Slot();

        var id = await Factory.CreateRequestAsync(world, start);

        var actions = await ActionsAsync(world.HostOrgId);
        Assert.Equal([OperatorActionCodes.CleaningRequest, OperatorActionCodes.SupplierChoose], actions.Select(action => action.ActionCode).Order(StringComparer.Ordinal));
        var chosen = actions.Single(action => action.ActionCode == OperatorActionCodes.SupplierChoose);
        Assert.Equal($"category.cleaning choice.supplier.{world.SupplierOrgId:N} day.wed", chosen.Conditions);
        Assert.Equal("arrival-3d", actions.Single(action => action.ActionCode == OperatorActionCodes.CleaningRequest).Moment);

        await SaveAsPersonAsync(world.HostUserId, async db => (await db.ServiceRequests.SingleAsync(request => request.Id == id)).LastRemindedAt = Now);
        var reminder = Assert.Single(await ActionsAsync(world.HostOrgId), action => action.ActionCode == OperatorActionCodes.SupplierRemind);
        Assert.Equal("category.cleaning", reminder.Conditions);
    }

    [PostgresFact]
    public async Task Prices_OfManyNights_AreOneActionWithItsDirection()
    {
        var workspace = await SeedAsync();
        var friday = Today.AddDays(10);
        while (friday.DayOfWeek != DayOfWeek.Friday)
            friday = friday.AddDays(1);
        PropertyDayRule Night(DateOnly day, decimal price) => new() { OrgId = workspace.OrgId, PropertyId = workspace.House.Id, StayDate = day, Price = price, UpdatedByUserId = workspace.OwnerId };

        await SaveAsPersonAsync(workspace.OwnerId, db =>
        {
            db.PropertyDayRules.AddRange(Night(friday, 100), Night(friday.AddDays(1), 100));
            return Task.CompletedTask;
        });
        Assert.Equal(OperatorActionConditions.WeekendNights, Assert.Single(await ActionsAsync(workspace.OrgId)).Conditions);

        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await SaveAsPersonAsync(workspace.OwnerId, async db => (await db.PropertyDayRules.ToListAsync()).ForEach(rule => rule.Price = 130));
        var raised = (await ActionsAsync(workspace.OrgId))[^1];
        Assert.Equal((OperatorActionCodes.PriceChange, $"{OperatorActionConditions.ChoiceUp} {OperatorActionConditions.WeekendNights}"), (raised.ActionCode, raised.Conditions));

        await SaveAsPersonAsync(workspace.OwnerId, async db => (await db.PropertyDayRules.ToListAsync()).ForEach(rule => rule.MinNights = 2));
        Assert.Equal(2, (await ActionsAsync(workspace.OrgId)).Count);
    }

    [PostgresFact]
    public async Task ReceiptAndDraft_AreWrittenWhenThePersonDecides()
    {
        var workspace = await SeedAsync();
        var draft = new ApprovalQueueItem
        {
            OrgId = workspace.OrgId,
            ItemType = ApprovalItemTypes.MessageDraft,
            ItemId = Guid.NewGuid(),
            ContentText = "Bozza (TEST)",
            Status = ApprovalStatus.Pending,
            ExpiresAt = Now.AddDays(2),
            PropertyId = workspace.House.Id,
            SituationCode = "wifi",
        };
        await Factory.WithDbAsync(async db =>
        {
            db.ApprovalQueueItems.Add(draft);
            await db.SaveChangesAsync();
        });

        await SaveAsPersonAsync(workspace.OwnerId, db =>
        {
            db.ManualComplianceProofs.Add(new ManualComplianceProof
            {
                OrgId = workspace.OrgId,
                PropertyId = workspace.House.Id,
                Kind = ManualProofKind.AlloggiatiReceipt,
                Day = Today,
                FileKey = "test/ricevuta.pdf",
                ContentType = "application/pdf",
                UploadedByUserId = workspace.OwnerId,
            });
            return Task.CompletedTask;
        });
        await SaveAsPersonAsync(workspace.OwnerId, async db =>
        {
            var item = await db.ApprovalQueueItems.SingleAsync(item => item.Id == draft.Id);
            (item.Status, item.ApprovedByUserId, item.ApprovedAt) = (ApprovalStatus.Approved, workspace.OwnerId, Now);
        });

        var actions = await ActionsAsync(workspace.OrgId);
        Assert.Equal("proof.alloggiatiReceipt", actions.Single(action => action.ActionCode == OperatorActionCodes.ReceiptUpload).Conditions);
        var approved = actions.Single(action => action.ActionCode == OperatorActionCodes.DraftApprove);
        Assert.Equal($"{OperatorActionConditions.ChoiceAsWritten} item.{ApprovalItemTypes.MessageDraft} situation.wifi", approved.Conditions);
    }

    [PostgresFact]
    public async Task Export_OfAFile_IsWrittenAndOfAPageIsNot()
    {
        var workspace = await SeedAsync();

        await AsPersonAsync(workspace.OwnerId, async services =>
        {
            await ExportAsync(services, StatusCodes.Status200OK, "application/json; charset=utf-8");
            await ExportAsync(services, StatusCodes.Status403Forbidden, "text/csv");
            await ExportAsync(services, StatusCodes.Status200OK, "text/csv");
        });

        var action = Assert.Single(await ActionsAsync(workspace.OrgId));
        Assert.Equal((OperatorActionCodes.ListExport, "list.guestRegister"), (action.ActionCode, action.Conditions));
    }

    private static Task ExportAsync(IServiceProvider services, int status, string contentType)
    {
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        http.Response.StatusCode = status;
        http.Response.ContentType = contentType;
        var context = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ResultExecutingContext(context, [], new EmptyResult(), new object());
        return new RecordsExportAttribute("guestRegister").OnResultExecutionAsync(executing, () => Task.FromResult(new ResultExecutedContext(context, [], executing.Result, new object())));
    }

    [PostgresFact]
    public async Task Action_WithTheSuggestionsTurnedOff_IsNotWritten()
    {
        var workspace = await SeedAsync();
        await SettingsAsync(workspace.OrgId, suggestions: false);

        await SaveAsPersonAsync(workspace.OwnerId, db =>
        {
            db.CalendarBlocks.Add(Block(workspace));
            return Task.CompletedTask;
        });
        await AsPersonAsync(workspace.OwnerId, services => ExportAsync(services, StatusCodes.Status200OK, "text/csv"));

        Assert.Empty(await ActionsAsync(workspace.OrgId));
    }
}

public class AgentLearningOffPostgresTests(AgentLearningOffFactory factory) : AgentLearningTestBase(factory), IClassFixture<AgentLearningOffFactory>
{
    [PostgresFact]
    public async Task WithTheFlagsOff_NothingAnswersAndNothingIsWritten()
    {
        var workspace = await SeedAsync();
        using var client = Client(workspace.OwnerId);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/memory")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SayAsync(client, "organization", "Le chiavi sono dal portiere")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/suggestions")).StatusCode);

        var start = RomeCalendar.DateInRome(Now).AddDays(2);
        var block = await client.PostAsJsonAsync($"/api/properties/{workspace.House.Id}/blocks", new { startDate = $"{start:yyyy-MM-dd}", endDate = $"{start.AddDays(1):yyyy-MM-dd}", reason = "Owner" });
        Assert.Equal(HttpStatusCode.Created, block.StatusCode);
        await AsPersonAsync(workspace.OwnerId, services => services.GetRequiredService<IOperatorActionLog>().RecordAsync(OperatorActionCodes.ListExport, AgentSubjectTypes.Organization, null, ["list.guestRegister"], CancellationToken.None));
        await InOrgAsync(workspace.OrgId, async services =>
        {
            Assert.False(services.GetRequiredService<IFeatureFlags>().IsOn(FeatureFlags.AgentMemory));
            var requests = services.GetRequiredService<IAgentMemoryRequests>();
            Assert.Equal(AgentMemoryRequestOutcome.Off, (await requests.HandleAsync(workspace.OrgId, workspace.OwnerId, "Ricordati che le chiavi sono dal portiere", new AgentMemoryPlace(), CancellationToken.None)).Outcome);
            Assert.Empty(await services.GetRequiredService<IAgentMemory>().RecallAsync(workspace.OrgId, new AgentMemoryQuery(new AgentSubject(AgentSubjectTypes.Property, workspace.House.Id), null, null), CancellationToken.None));
            await services.GetRequiredService<IAutomationSuggestions>().RecognizeAsync(workspace.OrgId, workspace.OwnerId, null, CancellationToken.None);
        });
        await Factory.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope().ServiceProvider.GetRequiredService<AgentLearningJob>().ExecuteAsync(CancellationToken.None);

        Assert.Empty(await ActionsAsync(workspace.OrgId));
        Assert.Empty(await SuggestionsAsync(workspace.OrgId));
        Assert.Empty(await MemoriesAsync(workspace.OrgId));
    }
}
