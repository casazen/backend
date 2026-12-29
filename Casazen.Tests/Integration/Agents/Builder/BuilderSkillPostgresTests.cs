using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Tests.Fixtures;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Agents.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The Builder with its recipes and with the memory of what each organization accepted.</summary>
public sealed class BuilderSkillFactory : AgentBuilderFactory
{
    protected override bool WithFutureFunctions => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentBuilderSkill}"] = "true",
            [$"Features:{FeatureFlags.RoutineCases}"] = "true",
        }));
    }
}

public class BuilderSkillPostgresTests(BuilderSkillFactory factory, ITestOutputHelper output) : AgentBuilderTestBase(factory), IClassFixture<BuilderSkillFactory>
{
    private const string Linen = "Ogni venerdì ordina la biancheria";
    private const string First = "yours_1";
    private const string ForFirstHouse = $"{Linen} per Casa Trastevere";
    private const string ForSecondHouse = $"{Linen} per Casa Navigli";

    private static object WantsLinen(string? house = null, string? ready = null, bool? exact = null) => Understood(
        "automation", Linen, names: house is null ? null : [("house", house)], starts: ready is null ? ["schedule"] : null, functions: ready is null ? ["bookings.arrivals"] : null, ready: ready, exact: exact);

    private static object LinenPlan(string time = "8:00", string[]? houses = null, string? ready = null) => Flow(
        "Biancheria del venerdì", "Ogni venerdì prepara l'ordine e, dopo il tuo sì, lo manda.",
        [
            Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]),
            Confirm("si", "Mando l'ordine?", ["conta"], "step.conta.ok"),
            Webhook("ordine", BuilderWorld.Shop, ["si"], when: "step.si.ok", input: ["conta"]),
        ],
        [At(time, 5)], houses: houses, ready: ready);

    private async Task<List<AgentBuilderExperience>> LearnedAsync(Guid orgId)
    {
        List<AgentBuilderExperience> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.AgentBuilderExperiences.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == orgId).OrderBy(row => row.CreatedAt).ToListAsync());
        return rows;
    }

    private async Task<JsonElement> SwitchedOnAsync(HttpClient client, JsonElement request)
    {
        var tried = await ConfirmAsync(client, request, "create");
        Assert.Equal("ready", StatusOf(tried));
        var done = await ConfirmAsync(client, tried, "create", "withinLimits");
        Assert.Equal("done", StatusOf(done));
        return done;
    }

    private static Guid FlowOf(JsonElement done) => done.GetProperty("result").GetProperty("flowId").GetGuid();

    private async Task<JsonElement> LinenOnAsync(HttpClient client, string text = ForFirstHouse, string house = "Casa Trastevere")
    {
        Thinks(WantsLinen(house), LinenPlan(houses: ["house_1"]));
        return await SwitchedOnAsync(client, await StartAsync(client, text));
    }

    /// <summary>What the model is told of the flows to start from, for this request.</summary>
    private async Task<string> ToldAsync(HttpClient client, string text = ForSecondHouse)
    {
        var script = Thinks(Understood("page", "Vedere le prenotazioni", page: Page("bookings")));
        await StartAsync(client, text);
        return Assert.Single(script.Requests).System;
    }

    [PostgresFact]
    public async Task Request_LikeOneThatWasAccepted_IsWrittenByTheCodeAndCostsLess()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);

        await LinenOnAsync(client);
        var first = Factory.Mind.Script.Requests;
        var again = Thinks(WantsLinen("Casa Navigli", First, exact: true));
        var second = await StartAsync(client, ForSecondHouse);

        Assert.Equal(("proposal", 2, 1), (StatusOf(second), first.Count, again.Requests.Count));
        Assert.Equal(["script", "confirm", "webhook"], KindsOf(second));
        var (before, after) = (await BuilderBill.InputAsync(first), await BuilderBill.InputAsync(again.Requests));
        output.WriteLine($"first: {before}, second: {after}");
        Assert.True(after < BuilderBill.MostToUnderstand + 500, $"second: {after}");
        Assert.True(after < before * 0.6, $"{before} -> {after}");

        // What was accepted once still has its own trial and its own yes, on its own house.
        await SwitchedOnAsync(client, second);
        var flows = await FlowsAsync(world.OrgId);
        Assert.Equal(3, flows.Count);
        Assert.Contains(flows, flow => flow.PropertyIds is [var house] && house == world.Navigli.Id);
    }

    [PostgresFact]
    public async Task Request_LikeOneThatWasAccepted_WithADifference_StartsFromIt()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        await LinenOnAsync(client);

        var script = Thinks(
            WantsLinen("Casa Navigli", First, exact: false),
            Flow("Biancheria di Navigli", "Ogni venerdì alle 10 prepara l'ordine.", [Keep("conta"), Keep("si"), Keep("ordine")], [At("10:00", 5)], houses: ["house_1"], ready: First));
        var second = await StartAsync(client, $"{ForSecondHouse} alle 10");

        Assert.Equal("proposal", StatusOf(second));
        Assert.Equal(["script", "confirm", "webhook"], KindsOf(second));
        Assert.Contains(First, script.Requests[1].System);
    }

    [PostgresFact]
    public async Task Request_ForTheSameHouse_IsAlreadyDone()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        await LinenOnAsync(client);

        var script = Thinks(WantsLinen("Casa Trastevere", First, exact: true));
        var second = await StartAsync(client, ForFirstHouse);

        Assert.Equal(("match", 1), (StatusOf(second), script.Requests.Count));
    }

    [PostgresFact]
    public async Task Experience_HasNoNamesAndIsNeverToldToAnotherOrganization()
    {
        var world = await WorldAsync();
        var other = await WorldAsync();
        Thinks(WantsLinen(), LinenPlan());
        var client = Client(world.OwnerId);

        await SwitchedOnAsync(client, await StartAsync(client, $"{Linen}. Chiedi a {BuilderWorld.GuestFirstName} {BuilderWorld.GuestLastName}, chiara@example.com, tel. 333 1234567"));

        var row = Assert.Single(await LearnedAsync(world.OrgId));
        Assert.Contains("biancheria", row.Asked);
        Assert.NotNull(row.PlanJson);
        Assert.All(new[] { BuilderWorld.GuestLastName, "example.com", "1234567", "[" }, word => Assert.DoesNotContain(word, row.Asked, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(First, await ToldAsync(client));
        Assert.DoesNotContain(First, await ToldAsync(Client(other.OwnerId)));
        Assert.Empty(await LearnedAsync(other.OrgId));
    }

    /// <summary>A flow somebody stopped, changed by hand or deleted is not what they want any more.</summary>
    [PostgresTheory]
    [InlineData("paused")]
    [InlineData("changed")]
    [InlineData("deleted")]
    public async Task Experience_OfAFlowNobodyWantsAnyMore_IsNotTrusted(string what)
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var flowId = FlowOf(await LinenOnAsync(client));
        Assert.Contains(First, await ToldAsync(client));

        await InOrgAsync(world.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var flow = await flows.GetAsync(world.OrgId, world.OwnerId, flowId, CancellationToken.None);
            if (what == "paused")
                await flows.PauseAsync(world.OrgId, world.OwnerId, flowId, CancellationToken.None);
            else if (what == "deleted")
                await flows.DeleteAsync(world.OrgId, world.OwnerId, flowId, CancellationToken.None);
            else
                await flows.AddVersionAsync(world.OrgId, world.OwnerId, flowId, new AgentVersionDraft(flow.Definition with { Goal = new AgentFlowGoal { Text = "Un altro lavoro." } }, "A mano", flow.Flow.ActiveVersion), CancellationToken.None);
        });

        Assert.DoesNotContain(First, await ToldAsync(client));
        await RetainAsync();
        Assert.Equal(what == "deleted" ? 0 : 1, (await LearnedAsync(world.OrgId)).Count);
    }

    [PostgresFact]
    public async Task Correction_MadeTwice_IsToldTheThirdTime()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        foreach (var house in new[] { "Casa Trastevere", "Casa Navigli" })
        {
            Thinks(WantsLinen(house), LinenPlan(houses: ["house_1"]), WantsLinen(), LinenPlan("9:30", ["house_1"]));
            var draft = await StartAsync(client, $"{Linen} per {house}");
            await SwitchedOnAsync(client, await AnswerDraftAsync(client, draft, "Spostalo alle 9:30"));
        }

        Assert.All(await LearnedAsync(world.OrgId), row => Assert.Equal("time_moved:09:30", row.Corrections));
        var script = Thinks(WantsLinen(), LinenPlan("9:30"));
        await StartAsync(client, "Ogni venerdì conta gli arrivi e prepara l'ordine degli asciugamani");

        Assert.Contains("moved the time to 09:30", script.Requests[1].System);
    }

    private async Task<JsonElement> AnswerDraftAsync(HttpClient client, JsonElement draft, string words)
    {
        var changed = await AnswerAsync(client, draft, words);
        Assert.Equal("proposal", StatusOf(changed));
        return changed;
    }

    [PostgresFact]
    public async Task Experience_GoesAwayWithTheGuestItSpeaksOf_AndForgetsWhoAsked()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        await LinenOnAsync(client);
        await Factory.WithDbAsync(async db =>
        {
            var row = await db.AgentBuilderExperiences.IgnoreQueryFilters().SingleAsync(item => item.OrgId == world.OrgId);
            row.Asked = $"biancheria per {BuilderWorld.GuestFirstName} {BuilderWorld.GuestLastName}".ToLowerInvariant();
            await db.SaveChangesAsync();
        });

        await InOrgAsync(world.OrgId, async services =>
        {
            var db = services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>();
            await services.GetRequiredService<Casazen.Core.Agents.Contracts.IAgentMemberDataEraser>().EraseAsync(world.OrgId, Guid.NewGuid(), world.OwnerId, CancellationToken.None);
            await db.SaveChangesAsync();
        });
        Assert.Null(Assert.Single(await LearnedAsync(world.OrgId)).UserId);

        await Factory.WithDbAsync(async db =>
        {
            await AgentGuestDataEraser.EraseAsync(db, await db.Guests.IgnoreQueryFilters().SingleAsync(guest => guest.Id == world.Booking.GuestId), Now, CancellationToken.None);
            await db.SaveChangesAsync();
        });
        Assert.Empty(await LearnedAsync(world.OrgId));
    }

    [PostgresFact]
    public async Task Experience_AfterAYear_IsDeleted()
    {
        var world = await WorldAsync();
        await LinenOnAsync(Client(world.OwnerId));
        await Factory.WithDbAsync(db => db.AgentBuilderExperiences.IgnoreQueryFilters().Where(row => row.OrgId == world.OrgId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.CreatedAt, Now.AddDays(-AgentBuilderExperience.RetentionDays - 1))));

        await RetainAsync();

        Assert.Empty(await LearnedAsync(world.OrgId));
    }

    private async Task RetainAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentLearningRetentionJob>().ExecuteAsync(CancellationToken.None);
    }

    /// <summary>The code of a recipe is run on the real functions, on houses that have stays, free nights and nothing to remind or to pay.</summary>
    [PostgresTheory]
    [InlineData("Ogni lunedì fammi l'elenco di chi arriva in settimana", "week-arrivals")]
    [InlineData("Ogni venerdì dimmi quali lavori hanno finito i fornitori, senza preparare pagamenti", "week-finished-jobs")]
    [InlineData("Se un fornitore non risponde sollecitalo ogni sera", "silent-suppliers")]
    [InlineData("Ogni venerdì prepara i pagamenti dei fornitori per i lavori conclusi", "weekly-supplier-payments")]
    [InlineData("Il lunedì abbassa il prezzo delle notti rimaste vuote", "empty-nights-discount")]
    [InlineData("Se dopo la partenza la casa resta libera, offri una notte in più", "free-night-offer")]
    [InlineData("La sera prima della partenza ricorda agli ospiti a che ora devono uscire", "departure-reminder")]
    [InlineData("Dimmi se chi pulisce chiude il lavoro senza foto", "missing-photos")]
    public async Task Recipe_AsItIs_IsTriedAndSwitchedOnWithoutWritingAnything(string text, string recipe)
    {
        var world = await WorldAsync();

        // A routine that writes to a guest is tried with the words of the AI, which here is not there: only the scripts have a past stay to run on.
        if (recipe != "departure-reminder")
            await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        var client = Client(world.OwnerId);
        var script = Thinks(Understood("automation", text, ready: recipe, exact: true));

        var draft = await StartAsync(client, text);
        Assert.Equal("proposal", StatusOf(draft));
        var tried = await ConfirmAsync(client, draft, "create");

        Assert.Equal(("ready", 1), (StatusOf(tried), script.Requests.Count));
        output.WriteLine(tried.GetProperty("test").GetRawText());
        Assert.Equal(0, tried.GetProperty("test").GetProperty("summary").GetProperty("fail").GetInt32());
        Assert.Equal("done", StatusOf(await ConfirmAsync(client, tried, "create", "withinLimits")));
    }

    /// <summary>The flow of the recipe, switched on as the Builder writes it, when a supplier really closes a cleaning: with a report and no picture the person is asked, with its picture nobody is.</summary>
    [PostgresTheory]
    [InlineData(0, AgentRunStatus.WaitingPerson)]
    [InlineData(1, AgentRunStatus.Done)]
    public async Task Recipe_OfTheMissingPhotos_AsksThePersonOnlyAboutACleaningClosedWithoutThem(int photos, AgentRunStatus expected)
    {
        var (world, stay) = await WithTheFlowOfTheMissingPhotosAsync();

        var (run, asked) = await EndsAsync(world, await JobAsync(world, stay, ServiceCategories.Cleaning, photos));

        Assert.Equal((expected, expected == AgentRunStatus.WaitingPerson ? 1 : 0), (run.Status, asked.Count));
        if (asked is [var question])
            Assert.Contains("mancano delle foto", question.QuestionJson, StringComparison.Ordinal);
    }

    /// <summary>More suppliers work for a stay and the end of each job opens the case of the stay: the cleaning closed without photos is not the job that has just ended.</summary>
    [PostgresFact]
    public async Task Recipe_OfTheMissingPhotos_SaysNothing_WhenAnotherJobOfTheSameStayEnds()
    {
        var (world, stay) = await WithTheFlowOfTheMissingPhotosAsync();
        await JobAsync(world, stay, ServiceCategories.Cleaning, photos: 0);

        var (run, asked) = await EndsAsync(world, await JobAsync(world, stay, ServiceCategories.Maintenance, photos: 0));

        Assert.Equal((AgentRunStatus.Done, 0), (run.Status, asked.Count));
    }

    /// <summary>The try looks at the same case and at the same proof as the real run: a past cleaning closed without photos shows the question before the flow is switched on.</summary>
    [PostgresTheory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 1, 0)]
    public async Task Recipe_OfTheMissingPhotos_IsTriedOnTheProofThatWasLeft(int photos, int ok, int ask)
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        await JobAsync(world, stay, ServiceCategories.Cleaning, photos);
        var client = Client(world.OwnerId);
        Thinks(Understood("automation", MissingPhotos, ready: "missing-photos", exact: true));

        var tried = await ConfirmAsync(client, await StartAsync(client, MissingPhotos), "create");

        output.WriteLine(tried.GetProperty("test").GetRawText());
        var summary = tried.GetProperty("test").GetProperty("summary");
        Assert.Equal(("ready", ok, ask, 0), (StatusOf(tried), summary.GetProperty("ok").GetInt32(), summary.GetProperty("ask").GetInt32(), summary.GetProperty("fail").GetInt32()));
    }

    /// <summary>The try of a flow that starts when a job ends looks at the jobs that ended: one a supplier was only asked for is not a case the flow would meet.</summary>
    [PostgresFact]
    public async Task Recipe_OfTheMissingPhotos_IsNotTriedOnAJobNobodyClosed()
    {
        var world = await WorldAsync();
        await JobAsync(world, await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8)), ServiceCategories.Cleaning, photos: 0);
        var open = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-4));
        await JobAsync(world, open, ServiceCategories.Cleaning, photos: 0, job => (job.Status, job.CompletedAt) = (ServiceRequestStatus.Richiesto, null));
        var client = Client(world.OwnerId);
        Thinks(Understood("automation", MissingPhotos, ready: "missing-photos", exact: true));

        var tried = await ConfirmAsync(client, await StartAsync(client, MissingPhotos), "create");

        output.WriteLine(tried.GetProperty("test").GetRawText());
        var summary = tried.GetProperty("test").GetProperty("summary");
        Assert.Equal(("ready", 0, 1, 0), (StatusOf(tried), summary.GetProperty("ok").GetInt32(), summary.GetProperty("ask").GetInt32(), summary.GetProperty("fail").GetInt32()));
    }

    /// <summary>A stay is tried once, on the last of its jobs: the many jobs of one stay do not take the place of the other stays in the try.</summary>
    [PostgresFact]
    public async Task Recipe_OfTheMissingPhotos_IsTriedOnEveryStayAlsoWhenOneHasManyJobs()
    {
        var world = await WorldAsync();
        var busy = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        for (var index = 0; index < 32; index++)
        {
            var minutes = index;
            await JobAsync(world, busy, ServiceCategories.Cleaning, photos: 0, job => job.UpdatedAt = Now.AddMinutes(-minutes));
        }

        await JobAsync(world, await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-20)), ServiceCategories.Cleaning, photos: 1, job => job.UpdatedAt = Now.AddDays(-2));
        var client = Client(world.OwnerId);
        Thinks(Understood("automation", MissingPhotos, ready: "missing-photos", exact: true));

        var tried = await ConfirmAsync(client, await StartAsync(client, MissingPhotos), "create");

        output.WriteLine(tried.GetProperty("test").GetRawText());
        var summary = tried.GetProperty("test").GetProperty("summary");
        Assert.Equal(("ready", 2, 0), (StatusOf(tried), summary.GetProperty("ok").GetInt32() + summary.GetProperty("ask").GetInt32(), summary.GetProperty("fail").GetInt32()));
    }

    /// <summary>The no of a supplier kept in reserve records no event: its job is not a case that a flow started by a refusal would meet.</summary>
    [PostgresFact]
    public async Task Trial_OfAFlowThatStartsFromARefusal_LeavesOutTheSupplierKeptInReserve()
    {
        var world = await WorldAsync();
        var refused = await JobAsync(
            world, await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8)), ServiceCategories.Cleaning, photos: 0, job => (job.Status, job.CompletedAt) = (ServiceRequestStatus.Rifiutato, null));
        await JobAsync(world, await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-20)), ServiceCategories.Cleaning, photos: 0, job =>
        {
            (job.Status, job.CompletedAt) = (ServiceRequestStatus.Rifiutato, null);
            (job.Group, job.GroupRole) = (new ServiceRequestGroup { OrgId = world.OrgId, PrimaryDueAt = Now }, ServiceRequestGroupRole.Backup);
        });

        var cases = await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAgentSubjects>().RecentJobsAsync(world.OrgId, ["supplierJobDeclined"], null, 10, CancellationToken.None));

        Assert.Equal([refused.Id], cases.Select(found => found.Id));
    }

    /// <summary>
    /// The try of a flow that starts when a job ends looks at the job as the supplier left it: one that was paid since reads as finished, and the photos that are missing from
    /// it are a no the flow has to deal with. What a person asks now reads the same job as it is.
    /// </summary>
    [PostgresFact]
    public async Task Trial_OpenedByAJobThatWasPaidSince_ReadsItAsTheSupplierLeftIt()
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        var job = await JobAsync(world, stay, ServiceCategories.Cleaning, photos: 0, paid => paid.Status = ServiceRequestStatus.Pagato);
        var opened = new AgentSubject(AgentSubjectTypes.ServiceRequest, job.Id, stay.PropertyId, stay.Id).AsItsEventOpens();

        var (inATry, asItIs, photos) = await InOrgAsync(world.OrgId, async services =>
        {
            var status = services.GetRequiredService<IAgentToolCatalog>().Find("cleaning.status")!;
            var call = new AgentToolCall(world.OrgId, world.OwnerId, null, "test:try", AgentJson.ToElement(new { bookingId = stay.Id }), DryRun: true) { OfAJob = true };
            var check = services.GetRequiredService<IAgentGoalCheckCatalog>().Find(CleaningPhotosPresentCheck.Name)!;
            return (
                await status.ExecuteAsync(call, CancellationToken.None),
                await status.ExecuteAsync(call with { DryRun = false }, CancellationToken.None),
                await check.EvaluateAsync(new AgentCheckContext(world.OrgId, opened, world.OwnerId, Now, Now.AddHours(4), DryRun: true) { IsTrial = true }, CancellationToken.None));
        });

        output.WriteLine(inATry.Output!.Value.GetRawText());
        Assert.Equal(("completed", "paid"), (StateOf(inATry), StateOf(asItIs)));
        Assert.Equal((false, CleaningCaseCodes.PhotosMissing), (photos.Passed, photos.ReasonCode));

        static string? StateOf(AgentToolResult result) => result.Output!.Value.GetProperty("request").GetProperty("state").GetString();
    }

    /// <summary>
    /// The page of a run, and a run that only simulates what it writes, look at the cleaning of a stay that is over as it is: only the try of a flow goes back to before
    /// anybody was asked.
    /// </summary>
    [PostgresFact]
    public async Task Control_OfACleaningThatIsOver_GoesBackOnlyInTheTryOfAFlow()
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        await JobAsync(world, stay, ServiceCategories.Cleaning, photos: 1);
        var subject = new AgentSubject(AgentSubjectTypes.Booking, stay.Id, stay.PropertyId, stay.Id);

        var (onThePage, inATry) = await InOrgAsync(world.OrgId, async services =>
        {
            var check = services.GetRequiredService<IAgentGoalCheckCatalog>().Find(CleaningCompletedCheck.Name)!;
            var context = new AgentCheckContext(world.OrgId, subject, world.OwnerId, Now, Now.AddHours(4), DryRun: true);
            return (await check.EvaluateAsync(context, CancellationToken.None), await check.EvaluateAsync(context with { IsTrial = true }, CancellationToken.None));
        });

        Assert.Equal((true, (bool?)null), (onThePage.Passed, inATry.Passed));
    }

    /// <summary>The supplier of the job that opened a case is among its people also when the case is kept as the stay: its name stays out of what the AI and a webhook are sent.</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task People_OfACaseOpenedByAJob_HoldItsSupplier(bool keptAsTheStay)
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        var job = await JobAsync(world, stay, ServiceCategories.Cleaning, photos: 1);
        var subject = new AgentSubject(AgentSubjectTypes.ServiceRequest, job.Id, stay.PropertyId, stay.Id);

        var people = await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAgentSubjects>().PeopleAsync(world.OrgId, keptAsTheStay ? subject.AsItsEventOpens() : subject, CancellationToken.None));

        Assert.Contains(people, person => person is { Kind: AgentPersonKind.Supplier, Name: AgentRequestBusiness.Splendor });
    }

    private const string AcceptsThePrice = """
        const stay = input.case.bookingId;
        const offer = casazen.cleaning.status({ bookingId: stay }).request?.offer;
        if (!offer) return { nothingToDo: true };
        return casazen.supplier.acceptOffer({ bookingId: stay, amount: offer.amount });
        """;

    /// <summary>
    /// A flow that starts when a supplier sends a price is tried on the prices that wait for an answer, as the supplier left them: on a stay that is over too, where the try of
    /// any other flow goes back to before anybody was asked. Nobody said yet how far it goes by itself, so it would ask in both cases: for the yes within the limit, and
    /// because of the limit over it.
    /// </summary>
    [PostgresTheory]
    [InlineData(9000, "Accetto la proposta di Pulizie Splendor")]
    [InlineData(12000, "chiede 120 €. Il tuo limite è 100 €")]
    public async Task Flow_ThatStartsFromThePriceOfASupplier_IsTriedOnThePriceThatWaits(int cents, string asked)
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        var day = stay.CheckOutDate.Date;
        await JobAsync(world, stay, ServiceCategories.Cleaning, photos: 0, job =>
        {
            (job.Status, job.CompletedAt) = (ServiceRequestStatus.Richiesto, null);
            (job.ScheduledStartUtc, job.ScheduledEndUtc) = (day.AddHours(11), day.AddHours(13));
            (job.QuoteSentAt, job.QuoteTotalCents) = (day.AddHours(-20), cents);
            job.QuoteLinesJson = ServiceRequestJson.Serialize(new[] { new ServiceRequestQuoteLine("Pulizia", cents) });
        });
        const string Text = "Quando chi pulisce manda un preventivo accettalo se sta sotto i 100 euro";
        var client = Client(world.OwnerId);
        Thinks(
            Understood("automation", Text, starts: ["supplierQuoteReceived"], functions: ["cleaning.status", "supplier.accept_offer"]),
            Flow(
                "Preventivi delle pulizie", "Accetta il preventivo di chi pulisce.",
                [Script("accetta", "Accetta il preventivo di chi pulisce.", AcceptsThePrice, ["cleaning.status", "supplier.accept_offer"])], [On("supplierQuoteReceived")], maxAmount: 100));

        var tried = await ConfirmAsync(client, await StartAsync(client, Text), "create");

        output.WriteLine(tried.GetProperty("test").GetRawText());
        var only = Assert.Single(tried.GetProperty("test").GetProperty("cases").EnumerateArray());
        Assert.Equal(("ready", "ask"), (StatusOf(tried), only.GetProperty("outcome").GetString()));
        Assert.Contains(asked, only.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    private const string MissingPhotos = "Dimmi se chi pulisce chiude il lavoro senza foto";

    private async Task<(BuilderWorld World, Booking Stay)> WithTheFlowOfTheMissingPhotosAsync()
    {
        var world = await WorldAsync();
        var stay = await Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-8));
        var client = Client(world.OwnerId);
        Thinks(Understood("automation", MissingPhotos, ready: "missing-photos", exact: true));
        var tried = await ConfirmAsync(client, await StartAsync(client, MissingPhotos), "create");
        Assert.Equal("done", StatusOf(await ConfirmAsync(client, tried, "create", "withinLimits")));
        return (world, stay);
    }

    private async Task<ServiceRequest> JobAsync(BuilderWorld world, Booking stay, string category, int photos, Action<ServiceRequest>? change = null)
    {
        var end = Now.AddDays(-5);
        var job = new ServiceRequest
        {
            OrgId = world.OrgId,
            BookingId = stay.Id,
            PropertyId = stay.PropertyId,
            SupplierOrgId = world.Splendor,
            Category = category,
            Status = ServiceRequestStatus.Completato,
            QuotedAmountCents = 7000,
            ScheduledStartUtc = end.AddHours(-2),
            ScheduledEndUtc = end,
            CompletedAt = end,
            WorkPhotosJson = ServiceRequestJson.Serialize(Enumerable.Range(0, photos).Select(index => new ServiceRequestPhoto(Guid.NewGuid(), $"test/{index}.jpg", end))),
        };
        change?.Invoke(job);
        await Factory.WithDbAsync(async db =>
        {
            db.ServiceRequests.Add(job);
            await db.SaveChangesAsync();
        });
        return job;
    }

    // As when a supplier closes a job: the event CasaZen records, then the flows that start from it.
    private async Task<(AgentRun Run, List<AgentWait> Asked)> EndsAsync(BuilderWorld world, ServiceRequest job)
    {
        await InOrgAsync(world.OrgId, async services =>
        {
            services.GetRequiredService<IDomainEventRecorder>().Record(
                DomainEventType.ServiceRequestCompleted, job.Id, ServiceRequestEventPayload.Of(job, job.Status), ServiceRequestEventPayload.KeyOf(ServiceRequestEventPayload.CompletedKeyPrefix, job.Id), world.OrgId);
            await services.GetRequiredService<AppDbContext>().SaveChangesAsync();
        });
        await using (var scope = Factory.Services.CreateAsyncScope())
            await ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);

        var runId = Assert.Single(await RunsAsync(world.OrgId)).Id;
        for (var tick = 0; tick < 20 && await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None)) == AgentTickResult.Stepped; tick++)
        {
        }

        var asked = await InOrgAsync(world.OrgId, services => services.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking().Where(wait => wait.RunId == runId && wait.ResolvedAt == null).ToListAsync());
        return (Assert.Single(await RunsAsync(world.OrgId)), asked);
    }

    private Task<List<AgentRun>> RunsAsync(Guid orgId) =>
        InOrgAsync(orgId, services => services.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(run => run.OrgId == orgId).ToListAsync());

    [PostgresTheory]
    [InlineData(null, "proposal")]
    [InlineData("guests.reply", "asking")]
    public async Task Recipe_TheAiCannotChange_IsProposedAsItIs_OnlyWhenItDoesTheWholeJob(string? function, string status)
    {
        var world = await WorldAsync();
        const string Text = "Se un fornitore non risponde sollecitalo la sera";
        var broken = Flow("Solleciti", "Sollecita i fornitori.", [new { key = "x", kind = "agent", title = "Sollecita", tools = new[] { "supplier.shout" } }], [At("19:00")]);
        Thinks(Understood("automation", Text, ready: "silent-suppliers", functions: function is null ? null : [function]), broken, broken, broken, broken);

        Assert.Equal(status, StatusOf(await StartAsync(Client(world.OwnerId), Text)));
    }

    [PostgresTheory]
    [InlineData("Se un fornitore non risponde sollecitalo la sera", true)]
    [InlineData("Cambia il flusso delle pulizie: se un fornitore non risponde sollecitalo la sera", false)]
    public async Task Recipe_ThatDoesTheWholeJob_IsHiddenOnlyByAFlowThePersonSpeaksOf(string text, bool isReady)
    {
        var world = await WorldAsync();
        var script = Thinks(Understood("automation", text, flows: ["flow_1"], ready: "silent-suppliers", exact: true), Cannot("Serve una prova."), Cannot("Serve una prova."), Cannot("Serve una prova."));

        var request = await StartAsync(Client(world.OwnerId), text);

        Assert.Equal((isReady, isReady), (StatusOf(request) == "proposal", script.Requests.Count == 1));
    }

    [PostgresFact]
    public async Task Question_AboutWhichStay_IsNotAsked_WhenOnlyThePersonCanDoIt()
    {
        var world = await WorldAsync();
        Thinks(
            Understood("action", "Cancellare una prenotazione", question: Ask("Quale prenotazione vuoi cancellare?", "booking")),
            Done("Non posso cancellare una prenotazione: lo fai tu dalla sua pagina."));

        var answered = await StartAsync(Client(world.OwnerId), "disdici la prenotazione");

        Assert.NotEqual("asking", StatusOf(answered));
    }

    [PostgresFact]
    public async Task Question_BeforeTheFunctionIsOpened_GoesToWhoCallsIt()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", "Sconto del 15% da 14 notti su tutte le case", functions: ["pricing.set_stay_discounts"], question: Ask("Vuoi lo sconto anche per altre durate?", "choice", "Solo 14 notti", "Anche altre")),
            Done("Lo sconto è pronto."),
            new Call("pricing.set_stay_discounts", new { propertyIds = new[] { world.Trastevere.Id, world.Navigli.Id }, tiers = new[] { new { minNights = 14, percentOff = 15 } } }));

        var client = Client(world.OwnerId);
        var answered = await StartAsync(client, "sconto del 15% a chi prenota due settimane o più, su tutte le case");

        var state = AgentRequestState.FromStored((await StoredAsync(IdOf(answered))).StateJson);
        Assert.Equal(("asking", AgentRequestQuestionPurpose.Confirm, 0), (StatusOf(answered), state.Question?.Purpose, script.Remaining));
        Assert.Equal("pricing.set_stay_discounts", state.Action?.Tool);
        Assert.DoesNotContain("Lo sconto è pronto.", SaidBy(answered, "casazen"));
        Task<IReadOnlyList<StayDiscountTier>?> DiscountsAsync(Guid id) => InOrgAsync(world.OrgId, services => services.GetRequiredService<IStayDiscountService>().GetAsync(id));
        Assert.Empty(await DiscountsAsync(world.Trastevere.Id) ?? []);
        Assert.Empty(await DiscountsAsync(world.Navigli.Id) ?? []);

        Thinks(Done("Sconto salvato."));
        Assert.Equal("done", StatusOf(await AnswerAsync(client, answered, "yes")));
        Assert.Equal(new StayDiscountTier(14, 15), Assert.Single(await DiscountsAsync(world.Trastevere.Id) ?? []));
        Assert.Equal(new StayDiscountTier(14, 15), Assert.Single(await DiscountsAsync(world.Navigli.Id) ?? []));
    }

    [PostgresFact]
    public async Task Write_ReportedAsDoneWithoutCallingTheFunction_NeverReachesThePersonAsDone()
    {
        var world = await WorldAsync();
        const string Claim = "Ho applicato lo sconto.";
        var script = Thinks(Understood("action", "Sconto del 15% da 14 notti", functions: ["pricing.set_stay_discounts"]), Done(Claim), Done(Claim));

        var response = await StartAsync(Client(world.OwnerId), "Imposta lo sconto del 15% da 14 notti su tutte le case");

        var state = AgentRequestState.FromStored((await StoredAsync(IdOf(response))).StateJson);
        Assert.Equal(("asking", AgentRequestQuestionPurpose.Retry, 0), (StatusOf(response), state.Question?.Purpose, script.Remaining));
        Assert.Null(state.Result);
        Assert.DoesNotContain(Claim, SaidBy(response, "casazen"));
        Assert.Empty(state.Turns);
    }

    [PostgresFact]
    public async Task Read_ReportedWithoutLookingUpTheData_GetsOneChanceToUseTheFunction()
    {
        var world = await WorldAsync();
        var script = Thinks(Understood("action", "Contare gli arrivi", functions: ["bookings.arrivals"]), Done("Ci sono 500 arrivi."),
            new Call("bookings.arrivals", new { days = 7 }), Done("Nei prossimi giorni arriva un ospite."));

        var response = await StartAsync(Client(world.OwnerId), "Quanti ospiti arrivano nei prossimi sette giorni?");

        Assert.Equal(("done", 0), (StatusOf(response), script.Remaining));
        Assert.DoesNotContain("Ci sono 500 arrivi.", SaidBy(response, "casazen"));
        Assert.Contains("Nei prossimi giorni arriva un ospite.", SaidBy(response, "casazen"));
        Assert.DoesNotContain("No successful result", script.Requests[^1].System, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task ReadyFlow_AboutOneDay_DoesNotBecomeAPermanentAlert()
    {
        var world = await WorldAsync();
        const string Words = "Ci sono stati addebiti respinti oggi?";
        var script = Thinks(Understood("action", Words, ready: "failed-payment-alert", exact: true), Asks("Quale prenotazione?", "booking"));

        var response = await StartAsync(Client(world.OwnerId), Words);

        Assert.Equal(("asking", 0), (StatusOf(response), script.Remaining));
        Assert.False(response.TryGetProperty("proposal", out var draft) && draft.ValueKind == JsonValueKind.Object);
    }

    [PostgresFact]
    public async Task Question_WithoutAFunction_IsReadAgainToDecide()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("action", "Togliere il soggiorno di La Rocca", question: Ask("Vuoi toglierlo del tutto o spostarlo?", "choice", "Toglierlo", "Spostarlo")),
            Understood("unsupported", ""));

        var answered = await StartAsync(Client(world.OwnerId), "La Rocca non viene più: togli il soggiorno");

        Assert.Equal(("notPossible", 0), (StatusOf(answered), script.Remaining));
        Assert.Contains("do not use question", script.Requests[^1].System, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("failed-payment-alert", "Addebito respinto? Devo saperlo")]
    [InlineData("late-cleaning-alert", "Hanno sforato l'orario e la casa non è ancora chiusa? Fammelo sapere subito")]
    public async Task ReadyFlowThatWaitsForSomething_TakenForAnActionOfNow_IsProposed(string ready, string words)
    {
        var world = await WorldAsync();
        var script = Thinks(Understood("action", words, ready: ready, exact: true));

        var proposed = await StartAsync(Client(world.OwnerId), words);

        Assert.Equal(("proposal", 0), (StatusOf(proposed), script.Remaining));
    }

    [PostgresFact]
    public async Task Question_ThatNothingBetterComesOutOf_IsAsked()
    {
        var world = await WorldAsync();
        const string Asked = "Vuoi venderle in automatico o solo vederle?";
        var script = Thinks(Understood("unclear", "", question: Ask(Asked, "choice", "Venderle", "Vederle")), Understood("unclear", ""));

        var asked = await StartAsync(Client(world.OwnerId), "le notti buche attaccate a un soggiorno vendile a chi deve ancora arrivare");

        var state = AgentRequestState.FromStored((await StoredAsync(IdOf(asked))).StateJson);
        Assert.Equal((0, Asked), (script.Remaining, state.Question?.Text));
    }

    [PostgresFact]
    public async Task Flow_GivenUpOn_WhenACardSaysHow_IsAskedOnceMore()
    {
        var world = await WorldAsync();
        const string Text = "avvisami quando il fornitore accetta il lavoro";
        var script = Thinks(Understood("automation", Text, starts: ["supplierJobAgreed"]), Cannot("Nessuna funzione avvisa"), Cannot("Nessuna funzione avvisa"));

        await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(0, script.Remaining);
        Assert.Contains("this can be done", script.Requests[^1].Messages[^1].Content, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Action_GivenUpOn_WhenItsFunctionIsThere_IsTriedOnceMore()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("action", "Usare i prezzi consigliati di giugno", functions: ["pricing.apply"]),
            Json(new { status = "cannot", lacking = Lack("Prezzi suggeriti non disponibili", function: "pricing.propose") }), Asks("Quale casa intendi?", "house"));

        await StartAsync(Client(world.OwnerId), "Usa i prezzi consigliati per tutto giugno");

        Assert.Equal(0, script.Remaining);
        Assert.Contains(script.Requests[^1].Messages, message => message.Content.Contains("it is there", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Cancelling_ABookingNobodyFinds_IsSaidToBeForThePerson_WithoutAskingWhichOne()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("unsupported", "Annullare la prenotazione", names: [("booking", "Quaranta")]), Json(new { status = "cannot", lacking = Lack("Annullare una prenotazione") }));

        var answered = await StartAsync(Client(world.OwnerId), "Annulla la prenotazione di Quaranta");

        Assert.NotEqual("asking", StatusOf(answered));
        Assert.NotEmpty(script.Requests);
    }

    [PostgresFact]
    public async Task Request_WithoutPayments_IsNeverAnsweredWithOne()
    {
        var world = await WorldAsync();
        const string Text = "Il venerdì guarda i lavori finiti dai fornitori, senza preparare pagamenti";
        var pays = Flow("Lavori", "Prepara i pagamenti.", [new { key = "paga", kind = "builtin", title = "Prepara il pagamento", target = "supplier.payment" }], [At("09:00")]);
        var script = Thinks(
            Understood("automation", "Guardare i lavori finiti", starts: ["schedule"], functions: ["supplier.requests"]),
            pays,
            Json(new { steps = new[] { Script("conta", "Conta i lavori finiti.", "return { jobs: casazen.supplier.requests({ state: 'completed' }).total };", ["supplier.requests"]) } }));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Equal(["script"], KindsOf(draft));
        Assert.Contains(BuilderTrade.PaymentNotWanted, AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
    }

    /// <summary>«Accetta tu il prezzo» was written as the step that pays the supplier: the model is told which step pays and which function does what was asked.</summary>
    [PostgresFact]
    public async Task Payment_PutWhereAPriceIsAccepted_GoesBackNamingTheStepAndTheFunctionThatAccepts()
    {
        var world = await WorldAsync();
        const string Text = "Quando chi pulisce manda il prezzo accettalo tu se sta sotto i 50 euro, il resto lo decido io";
        var script = Thinks(
            Understood("automation", Text, starts: ["supplierQuoteReceived"], functions: ["cleaning.status", "supplier.accept_offer"]),
            Flow(
                "Prezzi delle pulizie", "Accetta il prezzo di chi pulisce.",
                [new { key = "accetta", kind = "builtin", title = "Accetta il prezzo", target = "supplier.payment" }], [On("supplierQuoteReceived")], maxAmount: 50),
            Json(new { steps = new[] { Script("accetta", "Accetta il prezzo di chi pulisce.", AcceptsThePrice, ["cleaning.status", "supplier.accept_offer"]) } }));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Equal(["script"], KindsOf(draft));
        var told = script.Requests[^1].Messages[^1].Content;
        Assert.Contains("accetta pays a supplier", told, StringComparison.Ordinal);
        Assert.Contains("done by supplier.accept_offer, called in a script step", told, StringComparison.Ordinal);
        Assert.Contains(BuilderTrade.PaymentNotAsked, AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
    }

    private const string AsksThePhotos = "Quando finiscono la pulizia controlla che ci siano le foto e se mancano fattele mandare";

    private const string AsksForProof = """
        const stay = input.case.bookingId;
        const proof = casazen.cleaning.proof({ bookingId: stay });
        if (!proof.photosMissing) return { nothingToDo: true };
        return casazen.cleaning.askProof({ bookingId: stay });
        """;

    private const string TellsWhatIsMissing = """
        const proof = casazen.cleaning.proof({ bookingId: input.case.bookingId });
        if (!proof.photosMissing) return { nothingToDo: true };
        return { summary: `Mancano ${proof.photosMissing} foto` };
        """;

    private static object[] AskingForProof() => [Script("chiedi", "Chiede le foto che mancano.", AsksForProof, ["cleaning.proof", "cleaning.ask_proof"])];

    private static object[] TellingWhatIsMissing() =>
        [Script("guarda", "Guarda le foto del lavoro.", TellsWhatIsMissing, ["cleaning.proof"]), Confirm("avvisa", "Mancano delle foto: guarda il lavoro.", ["guarda"], "step.guarda.ok")];

    /// <summary>
    /// The correction of a shape was accepted with a mistake of the trade in it: once the job is closed no photo can be added, so asking for them is refused every time. One
    /// call is left, and the model is told.
    /// </summary>
    [PostgresFact]
    public async Task Correction_AcceptedWithAMistakeOfTheTrade_IsSentBackOnceMore()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("automation", AsksThePhotos, starts: ["activityCompleted"], functions: ["cleaning.proof", "cleaning.ask_proof"]),
            Flow(
                "Foto delle pulizie", "Chiede le foto che mancano.",
                [new { key = "chiedi", kind = "script", title = "Chiede le foto", explanation = "Chiede le foto che mancano.", code = AsksForProof, tools = new[] { "cleaning.proof", "cleaning.ask_proof" }, when = "moon.full" }],
                [On("activityCompleted")]),
            Json(new { steps = AskingForProof() }),
            Json(new { steps = TellingWhatIsMissing() }));

        var draft = await StartAsync(Client(world.OwnerId), AsksThePhotos);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Equal(["script", "confirm"], KindsOf(draft));
        Assert.Contains("cleaning.ask_proof is refused", script.Requests[^1].Messages[^1].Content, StringComparison.Ordinal);
        Assert.Equal(["step.when_unknown", BuilderTrade.StartTooLate], AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
    }

    /// <summary>The mistake of the trade is still there after the last call: the ready flow that who understood the request had found near it is shown, because it works.</summary>
    [PostgresFact]
    public async Task Flow_ThatKeepsAMistakeOfTheTrade_GivesWayToTheReadyOneThatWasFound()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("automation", AsksThePhotos, starts: ["activityCompleted"], functions: ["cleaning.proof", "cleaning.ask_proof"], ready: "missing-photos"),
            Flow("Foto delle pulizie", "Chiede le foto che mancano.", AskingForProof(), [On("activityCompleted")]),
            Json(new { steps = AskingForProof() }));

        var draft = await StartAsync(Client(world.OwnerId), AsksThePhotos);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        var proposal = AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Proposal!;
        Assert.DoesNotContain(proposal.Definition.Steps, step => step.Tools.Contains("cleaning.ask_proof"));
        Assert.Contains(proposal.Definition.Steps, step => step.Tools.Contains("cleaning.proof"));
    }

    /// <summary>Who understood the request named the ready flow and not the moment: the new flow, started when the supplier accepts, would still ask for photos of work not done yet.</summary>
    [PostgresFact]
    public async Task Flow_StartedBeforeTheEnd_WhenTheReadyOneFoundStartsThere_StartsThereToo()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("automation", AsksThePhotos, ready: "missing-photos"),
            Flow("Foto delle pulizie", "Chiede le foto che mancano.", AskingForProof(), [On("supplierJobAgreed")]),
            Json(new { steps = AskingForProof() }));

        var draft = await StartAsync(Client(world.OwnerId), AsksThePhotos);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        var proposal = AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Proposal!;
        Assert.Equal("activityCompleted", Assert.Single(proposal.Definition.Triggers).Event);
        Assert.DoesNotContain(proposal.Definition.Steps, step => step.Tools.Contains("cleaning.ask_proof"));
    }

    /// <summary>«Vorrei sapere appena confermano»: the only payment in the list was taken for it, and then the routine came without its body until no call was left.</summary>
    [PostgresFact]
    public async Task Alert_WrittenWithoutItsBodyToTheEnd_IsProposedAnyway_AndNoPaymentWasShown()
    {
        var world = await WorldAsync();
        const string Text = "Vorrei sapere appena qualcuno mi conferma la pulizia";
        var empty = new { steps = new[] { new { key = "notifica", kind = "routine", title = "Avviso" } } };
        var script = Thinks(
            Understood("automation", Text, starts: ["supplierJobAgreed"], routine: true),
            Flow("Conferme delle pulizie", "Ti avvisa quando una pulizia è confermata.", [new { key = "notifica", kind = "routine", title = "Avviso" }], [On("supplierJobAgreed")]),
            Json(empty), Json(empty));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.DoesNotContain("- supplier.payment:", string.Join('\n', script.Requests.Select(request => request.System)), StringComparison.Ordinal);
        var routine = Assert.Single(AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Proposal!.Routines).Routine;
        Assert.Equal((RoutineEventType.SupplierJobAgreed, RoutineActionType.NotifyTeam), (routine.Event, Assert.Single(routine.Actions).Type));
    }

    /// <summary>«Se il controllo dice no, fai questo» written as work sent back to the step that comes after: there is one way to read it, and no call is spent on it.</summary>
    [PostgresFact]
    public async Task Work_SentOnToTheStepThatComesAfter_NeedsNoCorrection()
    {
        var world = await WorldAsync();
        const string Text = "Quando finiscono la pulizia, se mancano le foto dimmelo";
        var script = Thinks(
            Understood("automation", Text, starts: ["activityCompleted"], functions: ["cleaning.proof"]),
            Flow(
                "Foto delle pulizie", "Ti dice quando mancano le foto.",
                [
                    new { key = "controlla", kind = "check", title = "Controlla le foto", checks = new[] { "cleaning.photosPresent" }, onReject = new { to = "avvisa", max = 1 } },
                    Confirm("avvisa", "Mancano delle foto: guarda il lavoro.", ["controlla"]),
                ],
                [On("activityCompleted")]));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        var proposal = AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Proposal!;
        Assert.Equal((null, "step.controlla.rejected"), (proposal.Definition.Find("controlla")!.OnReject, proposal.Definition.Find("avvisa")!.When));
    }

    [PostgresFact]
    public async Task ReadyFlow_GivenUpForADetail_IsAskedOnceMore()
    {
        var world = await WorldAsync();
        const string Text = "Se dopo la partenza la casa resta libera, offri all'ospite una notte in più a 70 euro";
        var script = Thinks(
            Understood("automation", Text, ready: "free-night-offer"),
            Cannot("Il prezzo lo calcola CasaZen."),
            Json(new { ready = "free-night-offer", words = "Offre la notte in più al prezzo che calcola CasaZen, non a 70 euro." }));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Contains("free-night-offer", script.Requests[^1].Messages[^1].Content, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Script_ThatStopsOnTheDataOfToday_GoesBackBeforeItIsProposed()
    {
        var world = await WorldAsync();
        const string Text = "Ogni mattina dimmi quante case attive ho";
        object Plan(string code) => Flow(
            "Case attive", "Ti dice quante case sono attive.",
            [Script("conta", "Conta le case.", code, ["properties.list"]), new { key = "mostra", kind = "confirm", title = "Mostra", message = "Ecco le case attive: va bene?", after = new[] { "conta" }, when = "step.conta.ok" }],
            [At("08:00")]);
        var script = Thinks(
            Understood("automation", Text, starts: ["schedule"], functions: ["properties.list"]),
            Plan("const houses = casazen.properties.list({}); return { summary: 'Case attive: ' + houses.filter(h => h.active).length };"),
            Plan("const { properties } = casazen.properties.list({}); return { summary: 'Case attive: ' + properties.filter(h => h.active).length };"));

        var draft = await StartAsync(Client(world.OwnerId), Text);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Equal([BuilderProblem.ScriptStops], AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
    }

    [PostgresFact]
    public async Task Owners_AreGivenAsTheirOutlineSays()
    {
        var world = await WorldAsync();
        await Factory.WithDbAsync(db => db.Orgs.IgnoreQueryFilters().Where(org => org.Id == world.OrgId).ExecuteUpdateAsync(set => set.SetProperty(org => org.PlanTier, PlanTier.Agency)));

        var result = await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            "owners.list", new AgentToolCall(world.OrgId, world.OwnerId, null, "proprietari", AgentJson.ToElement(new { }), false),
            new AgentExecutionLimits(12, 60_000, 60, "EUR", AgentAutonomy.WithinLimits, ["owners.list"], null), CancellationToken.None));

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        Assert.NotEqual(0, result.Output!.Value.GetProperty("total").GetInt32());
        ToolOutline.AssertHolds(Factory.Services.GetRequiredService<IAgentToolCatalog>().Find("owners.list")!.Descriptor, result.Output!.Value);
    }

    [PostgresFact]
    public async Task Draft_ThatRepeatsAFlowThatIsThere_KeepsOnlyItsOwnWork()
    {
        var world = await WorldAsync();
        var payment = new { key = "paga", kind = "builtin", title = "Prepara il pagamento", target = "supplier.payment" };
        var script = Thinks(
            Understood("automation", "Pagare chi pulisce dopo la partenza", starts: ["checkoutOccurred"], functions: ["supplier.payment.prepare"]),
            Flow("Pulizia e pagamento", "Chiede la pulizia e prepara il pagamento.",
                [Script("chiedi", "Chiede la pulizia.", "return casazen.supplier.request({ supplierId: input.case.propertyId, bookingId: input.case.bookingId, category: 'cleaning' });", ["supplier.request"]), payment],
                [On("checkoutOccurred")]),
            Flow("Pagamento", "Prepara il pagamento.", [payment], [On("checkoutOccurred")]));

        var draft = await StartAsync(Client(world.OwnerId), "Dopo la partenza prepara il pagamento di chi ha pulito");

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
        Assert.Equal(["check", "builtin"], KindsOf(draft));
        Assert.Contains(BuilderProblem.AlreadyThere, AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
    }

    [PostgresFact]
    public async Task Detail_OfAnAutomation_IsReadInTheDraftAndNotAskedFirst()
    {
        var world = await WorldAsync();
        var script = Thinks(Understood("automation", Linen, starts: ["schedule"], functions: ["bookings.arrivals"], question: Ask("Per quale casa?", "house")), LinenPlan());

        var draft = await StartAsync(Client(world.OwnerId), Linen);

        Assert.Equal(("proposal", 0), (StatusOf(draft), script.Remaining));
    }

    [PostgresFact]
    public async Task Templates_PeopleSee_AreNotTheRecipes()
    {
        var world = await WorldAsync();

        var keys = (await ReadAsync(await Client(world.OwnerId).GetAsync("/api/agents/templates"))).EnumerateArray().Select(flow => flow.GetProperty("key").GetString()!).ToList();

        Assert.NotEmpty(keys);
        Assert.Empty(keys.Intersect(BuilderRecipes.Keys));
    }

    [PostgresFact]
    public async Task Plan_HeavierThanItNeeds_IsCorrectedOnceAndCanBeSwitchedOn()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(
            Understood("automation", "Contare i letti", starts: ["schedule"], functions: ["bookings.arrivals"]),
            Flow("Letti", "Conta i letti.", [Agent("conta", "Conta", "Deve decidere quali letti servono.", ["bookings.arrivals"], message: "Conta i letti da preparare.")], [At("08:00")]),
            Json(new { steps = new[] { Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]) } }));

        var draft = await StartAsync(client, "Ogni giorno conta i letti da preparare");

        Assert.Equal(("proposal", 3, 0), (StatusOf(draft), script.Requests.Count, script.Remaining));
        Assert.Equal(["script"], KindsOf(draft));
        Assert.Contains(BuilderArchitect.AgentNotNeeded, AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning!.Refused);
        await SwitchedOnAsync(client, draft);
    }

    [PostgresFact]
    public async Task Plan_ThatPaysBeforeTheCheck_GetsTheCheck()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(
            Understood("automation", "Preparare il pagamento", starts: ["checkoutOccurred"], functions: ["supplier.payment.prepare"]),
            Flow("Pagamento", "Prepara il pagamento di chi ha lavorato.", [new { key = "paga", kind = "builtin", title = "Prepara il pagamento", target = "supplier.payment" }], [On("checkoutOccurred")]));

        var draft = await StartAsync(client, "Alla partenza prepara il pagamento di chi ha pulito");

        Assert.Equal(("proposal", 2), (StatusOf(draft), script.Requests.Count));
        Assert.Equal(["check", "builtin"], KindsOf(draft));
        await SwitchedOnAsync(client, draft);
        var flow = Assert.Single(await FlowsAsync(world.OrgId), flow => flow.Name == "Pagamento");
        Assert.Equal(AgentFlowStatus.Active, flow.Status);
    }
}

/// <summary>With the flag off the Builder knows what it knew before, and keeps nothing.</summary>
public class BuilderWithoutSkillPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    [PostgresFact]
    public async Task Request_LeavesNothingBehindAndNamesNoRecipe()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        const string Text = "Il giorno prima dell'arrivo manda all'ospite l'indirizzo e come entrare";
        var script = Thinks(
            Understood("automation", Text, starts: ["beforeCheckin"], routine: true),
            Flow("Indicazioni", "Manda le indicazioni.", [Routine("indicazioni", "Indicazioni", "BeforeCheckin", [Message("Ciao {{guest_name}}, a domani.")], days: 1)]));

        var draft = await StartAsync(client, Text);
        Assert.Equal("done", StatusOf(await ConfirmAsync(client, await ConfirmAsync(client, draft, "create"), "create", "withinLimits")));

        Assert.All(script.Requests, request => Assert.All(BuilderRecipes.Keys, key => Assert.DoesNotContain(key, request.System)));
        Assert.Null(AgentRequestState.FromStored((await StoredAsync(IdOf(draft))).StateJson).Learning);
        await Factory.WithDbAsync(async db => Assert.False(await db.AgentBuilderExperiences.IgnoreQueryFilters().AnyAsync(row => row.OrgId == world.OrgId)));
    }
}
