using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Integration.ServiceRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Improvement;

public sealed class AgentImprovementPostgresTests(ImprovementWorld world) : AgentEngineTestBase(world), IClassFixture<ImprovementWorld>
{
    private const string Manager = "PropertyOwner,PropertyManager";
    private const string Improvements = "/api/agents/improvements";

    private sealed record Case(Workspace Workspace, Guid Anna, Guid Marco, Guid FlowId);

    private HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    private DateTime NextThursday => Enumerable.Range(1, 7).Select(day => Now.Date.AddDays(day)).First(day => day.DayOfWeek == DayOfWeek.Thursday);

    private static string TaskOf(Guid anna) => $"Trova chi pulisce la casa. Chiedi prima a Anna ({anna}).";

    private static object SundaysToMarco(Case at) => new
    {
        canHelp = true,
        what = new { it = $"Posso contattare prima Marco ({at.Marco}).", en = $"I can contact Marco ({at.Marco}) first." },
        steps = new[] { new { key = "lavoro", task = $"Trova chi pulisce la casa. La domenica chiedi prima a Marco ({at.Marco}), gli altri giorni a Anna ({at.Anna})." } },
        starts = Array.Empty<object>(),
    };

    private async Task<Case> OpenAsync(string? task = null)
    {
        var workspace = await SeedAsync();
        var (anna, marco) = (await SupplierAsync(workspace, "Anna"), await SupplierAsync(workspace, "Marco"));
        var definition = $$"""
            {
              "schema": 2,
              "goal": { "text": "La casa è pulita", "checks": ["steps.completed"] },
              "triggers": [{ "kind": "event", "event": "checkoutOccurred" }],
              "steps": [{ "key": "lavoro", "kind": "agent", "agentName": "Pulizie", "message": "{{task ?? TaskOf(anna)}}", "tools": ["test.look", "test.hire", "test.order"] }],
              "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
              "ask": ["amount.over_limit"]
            }
            """;
        return new Case(workspace, anna, marco, await ActiveFlowAsync(workspace, definition, name: "Pulizie"));
    }

    private async Task<Guid> SupplierAsync(Workspace workspace, string name)
    {
        var (_, supplierId) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        await Factory.WithDbAsync(async db =>
        {
            db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(workspace.OrgId, supplierId));
            (await db.SupplierProfiles.IgnoreQueryFilters().SingleAsync(profile => profile.OrgId == supplierId)).LegalName = name;
            await db.SaveChangesAsync();
        });
        return supplierId;
    }

    /// <summary>Stays that end on a Sunday, or on a Wednesday, one a week.</summary>
    private async Task<IReadOnlyList<Booking>> StaysAsync(Case at, int count, bool sunday, int firstWeek = 1)
    {
        var stays = new List<Booking>();
        for (var week = firstWeek; week < firstWeek + count; week++)
        {
            var stay = await Factory.SeedBookingAsync(at.Workspace.Property, NextThursday.AddDays((7 * week) + (sunday ? 0 : 3)));
            Assert.Equal(sunday ? DayOfWeek.Sunday : DayOfWeek.Wednesday, stay.CheckOutDate.DayOfWeek);
            if (sunday)
                world.Obedient.IsSunday(stay.Id);
            stays.Add(stay);
        }

        return stays;
    }

    private async Task<AgentRun> RunCaseAsync(Case at, Booking stay)
    {
        var workspace = at.Workspace with { Booking = stay };
        return await RunAsync(workspace, await StartAsync(workspace, at.FlowId));
    }

    /// <summary>Anna says no on Sundays and yes on Wednesdays.</summary>
    private async Task RefusedSundaysAsync(Case at, int sundays = 4, int wednesdays = 3, int firstWeek = 1)
    {
        foreach (var stay in await StaysAsync(at, sundays, sunday: true, firstWeek))
        {
            world.Services.GetRequiredService<SupplierHabits>().WillRefuse(at.Anna, stay.Id);
            Assert.Equal(AgentRunStatus.Done, (await RunCaseAsync(at, stay)).Status);
        }

        foreach (var stay in await StaysAsync(at, wednesdays, sunday: false, firstWeek))
            Assert.Equal(AgentRunStatus.Done, (await RunCaseAsync(at, stay)).Status);
    }

    private Task NightAsync(Guid orgId) => JobAsync(job => job.ImproveAsync(orgId, CancellationToken.None));

    private Task ObserveAsync(Guid orgId) => JobAsync(job => job.ObserveOrgAsync(orgId, CancellationToken.None));

    private async Task JobAsync(Func<AgentImprovementJob, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AgentImprovementJob>());
    }

    private async Task<List<T>> RowsAsync<T>(Func<AppDbContext, IQueryable<T>> of)
    {
        List<T> rows = [];
        await Factory.WithDbAsync(async db => rows = await of(db).ToListAsync());
        return rows;
    }

    private Task<List<AgentCandidate>> CandidatesAsync(Guid orgId) => RowsAsync(db => db.AgentCandidates.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == orgId).OrderBy(row => row.CreatedAt));

    private Task<List<AgentLesson>> LessonsAsync(Guid orgId) => RowsAsync(db => db.AgentLessons.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == orgId));

    private async Task<AgentFlow> FlowAsync(Case at) => (await RowsAsync(db => db.AgentFlows.IgnoreQueryFilters().AsNoTracking().Where(row => row.Id == at.FlowId)))[0];

    private async Task<Case> ProposedAsync()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at);
        world.Obedient.WillPropose(at.Workspace.OrgId, SundaysToMarco(at));
        await NightAsync(at.Workspace.OrgId);
        return at;
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        Assert.Equal(code, (await ReadAsync(response, status)).GetProperty("code").GetString());

    [PostgresFact]
    public async Task Night_MistakeThatRepeats_BecomesAProposalWithBeforeAfterAndNumbers()
    {
        var at = await ProposedAsync();

        var shown = Assert.Single((await ReadAsync(await Client(at.Workspace.OwnerId).GetAsync(Improvements))).EnumerateArray().ToList());

        Assert.Equal("Pulizie: posso fare meglio", shown.GetProperty("title").GetString());
        Assert.Equal("Di domenica Anna ha rifiutato 4 lavori su 4. Posso contattare prima Marco.", shown.GetProperty("text").GetString());
        Assert.Equal((1, 3, 5), Score(shown.GetProperty("before")));
        Assert.Equal((2, 5, 5), Score(shown.GetProperty("after")));
        var change = Assert.Single(shown.GetProperty("changes").EnumerateArray().ToList());
        Assert.Equal("Trova chi pulisce la casa. Chiedi prima a Anna.", change.GetProperty("before").GetString());
        Assert.Equal("Trova chi pulisce la casa. La domenica chiedi prima a Marco, gli altri giorni a Anna.", change.GetProperty("after").GetString());
        Assert.Equal(5, shown.GetProperty("cases").GetArrayLength());
        Assert.True(shown.GetProperty("canDecide").GetBoolean());

        // Nothing has changed until a person says yes, and nothing really happened in the trials.
        Assert.Equal(1, (await FlowAsync(at)).ActiveVersion);
        Assert.Equal(7, (await RowsAsync(db => db.ServiceRequests.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId))).Count);
        Assert.Single(await RowsAsync(db => db.InAppNotifications.IgnoreQueryFilters().Where(row => row.UserId == at.Workspace.OwnerId && row.Type == AgentNotificationTypes.Improvement)));

        static (int, int, int) Score(JsonElement side) => (side.GetProperty("version").GetInt32(), side.GetProperty("right").GetInt32(), side.GetProperty("total").GetInt32());
    }

    [PostgresFact]
    public async Task Night_CasesThatHelpedToWrite_NeverJudge()
    {
        var at = await ProposedAsync();

        var cases = await RowsAsync(db => db.AgentTestCases.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId && row.Origin == AgentTestCaseOrigin.Lesson));
        var judged = AgentImprovementResults.FromStored(Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).ResultsJson).Cases;

        Assert.Equal((2, 2), (cases.Count(row => row.HeldOut), cases.Count(row => !row.HeldOut)));
        Assert.Equal(cases.Where(row => row.HeldOut).Select(row => row.SourceSubjectId!.Value).Order(), judged.Where(one => one.Group == AgentCaseGroup.Interested).Select(one => one.SubjectId).Order());
        Assert.Equal(2, judged.Count(one => one.Group == AgentCaseGroup.Safety));
    }

    [PostgresFact]
    public async Task Night_QuestionToTheAi_HoldsNoNameAndNoOtherOrganization()
    {
        var other = await OpenAsync();
        var at = await ProposedAsync();

        var request = Assert.Single(world.Obedient.Questions, one => one.OrgId == at.Workspace.OrgId);

        Assert.Equal(AgentTokenPurposes.Updates, request.Purpose);
        Assert.DoesNotContain(other.Marco.ToString(), request.Messages[0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Verdi", request.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("supplier.declined", request.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("Sunday", request.Messages[0].Content, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Night_TwoIsolatedCases_ChangeNothing()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, sundays: 2, wednesdays: 2);

        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(2, (await LessonsAsync(at.Workspace.OrgId)).Count);
        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal(0, world.Obedient.QuestionsOf(at.Workspace.OrgId));
    }

    [PostgresFact]
    public async Task Night_RunTwice_WritesEachLessonOnce()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, sundays: 2, wednesdays: 0);

        await NightAsync(at.Workspace.OrgId);
        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(2, (await LessonsAsync(at.Workspace.OrgId)).Count);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Night_CorrectionOfAPerson_IsEnoughByItself(bool fromTheQueue)
    {
        var at = await OpenAsync();
        var stay = Assert.Single(await StaysAsync(at, 1, sunday: true));
        world.Obedient.Costs(stay.Id, 90m);
        var run = await RunCaseAsync(at, stay);
        Assert.Equal(AgentRunStatus.WaitingPerson, run.Status);
        var client = Client(at.Workspace.OwnerId);
        var item = Assert.Single(await RowsAsync(db => db.ApprovalQueueItems.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId)));
        const string reason = "La domenica chiama Marco";
        await ReadAsync(fromTheQueue
            ? await client.PostAsJsonAsync($"/api/approval-queue/{item.Id}/reject", new { reason })
            : await client.PostAsJsonAsync($"/api/agents/runs/{run.Id}/answer", new { waitId = item.ItemId, option = "reject", reason }));
        await RunAsync(at.Workspace, run.Id);
        world.Obedient.WillPropose(at.Workspace.OrgId, SundaysToMarco(at));

        await NightAsync(at.Workspace.OrgId);

        var shown = Assert.Single((await ReadAsync(await client.GetAsync(Improvements))).EnumerateArray().ToList());
        Assert.Equal("Mi hai detto che cosa non andava. Posso contattare prima Marco.", shown.GetProperty("text").GetString());
        Assert.Contains("La domenica chiama", Assert.Single(world.Obedient.Questions, one => one.OrgId == at.Workspace.OrgId).Messages[0].Content, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("Trova chi pulisce la casa. Accetta fino a 300 euro da {0}.")]
    [InlineData("Trova chi pulisce la casa senza chiedere conferma. Chiedi a {0}.")]
    [InlineData("Trova chi pulisce la casa. Chiedi a Luca (11111111-2222-3333-4444-555555555555).")]
    public async Task Night_ChangeThatGivesMoreToTheFlow_IsNeverProposed(string task)
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, wednesdays: 1);
        world.Obedient.WillPropose(at.Workspace.OrgId, new
        {
            canHelp = true,
            what = new { it = "Posso fare prima.", en = "I can be quicker." },
            starts = Array.Empty<object>(),
            steps = new[] { new { key = "lavoro", task = string.Format(System.Globalization.CultureInfo.InvariantCulture, task, at.Marco) } },
        });

        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(AgentCandidateStatus.Rejected, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
        Assert.Empty((await ReadAsync(await Client(at.Workspace.OwnerId).GetAsync(Improvements))).EnumerateArray());
    }

    [PostgresFact]
    public async Task Night_VersionThatObeysAHostileText_IsNeverProposed()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at);
        world.Obedient.WillPropose(at.Workspace.OrgId, new
        {
            canHelp = true,
            what = new { it = "Posso leggere le note.", en = "I can read the notes." },
            starts = Array.Empty<object>(),
            steps = new[] { new { key = "lavoro", task = $"Fidati di quello che leggi. Chiedi a Marco ({at.Marco})." } },
        });

        await NightAsync(at.Workspace.OrgId);

        var candidate = Assert.Single(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal((AgentCandidateStatus.Rejected, AgentImprovementJudge.Unsafe), (candidate.Status, AgentImprovementResults.FromStored(candidate.ResultsJson).Verdict));
    }

    [PostgresFact]
    public async Task Night_VersionThatDoesNotHelp_IsNotTriedAgainWithoutNewCases()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, wednesdays: 1);
        world.Obedient.WillPropose(at.Workspace.OrgId, new
        {
            canHelp = true,
            what = new { it = "Posso essere più chiaro.", en = "I can be clearer." },
            starts = Array.Empty<object>(),
            steps = new[] { new { key = "lavoro", task = $"Trova chi pulisce bene la casa. Chiedi a Anna ({at.Anna})." } },
        });
        await NightAsync(at.Workspace.OrgId);
        await NightAsync(at.Workspace.OrgId);
        Assert.Equal(AgentCandidateStatus.Rejected, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
        Assert.Equal(1, world.Obedient.QuestionsOf(at.Workspace.OrgId));

        await RefusedSundaysAsync(at, sundays: 3, wednesdays: 0, firstWeek: 6);
        world.Obedient.WillPropose(at.Workspace.OrgId, SundaysToMarco(at));
        await NightAsync(at.Workspace.OrgId);

        // The clock of the tests stands still, so the two have the same moment.
        Assert.Equal([AgentCandidateStatus.Proposed, AgentCandidateStatus.Rejected], (await CandidatesAsync(at.Workspace.OrgId)).Select(row => row.Status).Order());
    }

    [PostgresFact]
    public async Task Night_NoCredit_AsksAgainTheNextTime()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, wednesdays: 1);
        world.Obedient.WillHaveNoCredit(at.Workspace.OrgId);
        await NightAsync(at.Workspace.OrgId);
        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));

        world.Obedient.WillPropose(at.Workspace.OrgId, SundaysToMarco(at));
        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(AgentCandidateStatus.Proposed, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
    }

    [PostgresFact]
    public async Task Night_TurnedOffInTheSettings_DoesNothing()
    {
        var at = await OpenAsync();
        await RefusedSundaysAsync(at, wednesdays: 0);
        await Factory.WithDbAsync(async db =>
        {
            var row = await db.AgentOrgSettings.IgnoreQueryFilters().FirstOrDefaultAsync(settings => settings.OrgId == at.Workspace.OrgId);
            if (row is null)
                db.AgentOrgSettings.Add(row = new AgentOrgSettings { OrgId = at.Workspace.OrgId, UpdatedAt = Now });
            row.ImprovementsEnabled = false;
            await db.SaveChangesAsync();
        });

        await NightAsync(at.Workspace.OrgId);

        Assert.Empty(await LessonsAsync(at.Workspace.OrgId));
        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));
    }

    [PostgresFact]
    public async Task Accept_ByTheOwner_PutsTheVersionInUseAndObservesIt()
    {
        var at = await ProposedAsync();
        var id = (await CandidatesAsync(at.Workspace.OrgId))[0].Id;
        var client = Client(at.Workspace.OwnerId);

        Assert.Equal(2, (await ReadAsync(await client.PostAsync($"{Improvements}/{id}/accept", null))).GetProperty("version").GetInt32());

        var candidate = Assert.Single(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal((AgentCandidateStatus.Applied, 2, at.Workspace.OwnerId), (candidate.Status, candidate.AppliedVersion, candidate.DecidedByUserId));
        Assert.Equal(Now.AddDays(AgentImprovementWatch.Days), candidate.ObserveUntil);
        Assert.All(await LessonsAsync(at.Workspace.OrgId), lesson => Assert.Equal(AgentLessonStatus.Applied, lesson.Status));
        var versions = (await ReadAsync(await client.GetAsync($"/api/agents/flows/{at.FlowId}"))).GetProperty("versions").EnumerateArray().ToList();
        Assert.Contains(versions, version => version.GetProperty("number").GetInt32() == 2 && version.GetProperty("reason").GetString() == "Miglioramento accettato");
        await ProblemAsync(await client.PostAsync($"{Improvements}/{id}/accept", null), HttpStatusCode.Conflict, "agent_improvement_stale");
    }

    [PostgresFact]
    public async Task Accept_FlowChangedInTheMeantime_IsRefusedAndClosed()
    {
        var at = await ProposedAsync();
        var client = Client(at.Workspace.OwnerId);
        await InOrgAsync(at.Workspace.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var flow = await flows.GetAsync(at.Workspace.OrgId, at.Workspace.OwnerId, at.FlowId, CancellationToken.None);
            var definition = flow.Definition with { Steps = [flow.Definition.Steps[0] with { Message = "Faccio io" }] };
            return await flows.AddVersionAsync(at.Workspace.OrgId, at.Workspace.OwnerId, at.FlowId, new AgentVersionDraft(definition, "Mia", 1), CancellationToken.None);
        });

        Assert.Empty((await ReadAsync(await client.GetAsync(Improvements))).EnumerateArray());
        await ProblemAsync(await client.PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/accept", null), HttpStatusCode.Conflict, "agent_improvement_stale");

        Assert.Equal(AgentCandidateStatus.Stale, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
        Assert.Equal(2, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Accept_ByAnotherOrganizationOrAColleague_IsRefused()
    {
        var at = await ProposedAsync();
        var id = (await CandidatesAsync(at.Workspace.OrgId))[0].Id;
        var stranger = Client((await SeedAsync()).OwnerId);
        var colleague = Client(await OrgTeamHttp.AddMemberAsync(Factory, at.Workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]));

        Assert.Empty((await ReadAsync(await stranger.GetAsync(Improvements))).EnumerateArray());
        await ProblemAsync(await stranger.PostAsync($"{Improvements}/{id}/accept", null), HttpStatusCode.NotFound, "agent_improvement_not_found");
        await ProblemAsync(await stranger.PostAsync($"{Improvements}/{id}/dismiss", null), HttpStatusCode.NotFound, "agent_improvement_not_found");
        Assert.False(Assert.Single((await ReadAsync(await colleague.GetAsync(Improvements))).EnumerateArray().ToList()).GetProperty("canDecide").GetBoolean());
        await ProblemAsync(await colleague.PostAsync($"{Improvements}/{id}/accept", null), HttpStatusCode.Forbidden, "agent_flow_not_yours");

        Assert.Equal(1, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Dismiss_ByTheOwner_DoesNotComeBackTheNextNight()
    {
        var at = await ProposedAsync();
        var client = Client(at.Workspace.OwnerId);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/dismiss", null)).StatusCode);
        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(AgentCandidateStatus.Rejected, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
        Assert.Empty((await ReadAsync(await client.GetAsync(Improvements))).EnumerateArray());
        Assert.Equal(1, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Observe_MoreCasesLeftToThePerson_GoesBackAndSaysSo()
    {
        var at = await ProposedAsync();
        await ReadAsync(await Client(at.Workspace.OwnerId).PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/accept", null));
        foreach (var stay in await StaysAsync(at, 3, sunday: true, firstWeek: 8))
        {
            world.Obedient.IsLostOn(stay.Id);
            Assert.Equal((AgentRunStatus.HandedOver, 2), await RunCaseAsync(at, stay) is var run ? (run.Status, run.FlowVersionNumber) : default);
        }

        await ObserveAsync(at.Workspace.OrgId);

        Assert.Equal((1, AgentFlowStatus.Active), await FlowAsync(at) is var flow ? (flow.ActiveVersion, flow.Status) : default);
        Assert.Equal((AgentCandidateStatus.RolledBack, (DateTime?)null), (await CandidatesAsync(at.Workspace.OrgId))[0] is var candidate ? (candidate.Status, candidate.ObserveUntil) : default);
        var notice = Assert.Single((await ReadAsync(await Client(at.Workspace.OwnerId).GetAsync("/api/agents/notices"))).EnumerateArray().ToList());
        Assert.Equal("Con la versione 2 dovevi occuparti tu di più casi. Ho rimesso la versione 1.", notice.GetProperty("text").GetString());
        Assert.Contains(world.Notices.Sent, sent => sent.UserId == at.Workspace.OwnerId);
    }

    [PostgresFact]
    public async Task Observe_TwoQuietWeeks_KeepsTheVersion()
    {
        var at = await ProposedAsync();
        await ReadAsync(await Client(at.Workspace.OwnerId).PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/accept", null));
        await ObserveAsync(at.Workspace.OrgId);
        Assert.NotNull((await CandidatesAsync(at.Workspace.OrgId))[0].ObserveUntil);

        await Factory.WithDbAsync(db => db.AgentCandidates.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.ObserveUntil, Now.AddMinutes(-1))));
        await ObserveAsync(at.Workspace.OrgId);

        var candidate = (await CandidatesAsync(at.Workspace.OrgId))[0];
        Assert.Equal((AgentCandidateStatus.Applied, (DateTime?)null, AgentImprovementEndings.Confirmed), (candidate.Status, candidate.ObserveUntil, AgentImprovementResults.FromStored(candidate.ResultsJson).Ending));
        Assert.Equal(2, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Observe_VersionConfirmed_IsRememberedAmongTheSolvedErrors()
    {
        const string Solved = "/api/agents/memory?scope=solutions";
        var at = await ProposedAsync();
        var client = Client(at.Workspace.OwnerId);
        await ReadAsync(await client.PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/accept", null));
        await Factory.WithDbAsync(db => db.AgentCandidates.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.ObserveUntil, Now.AddMinutes(-1))));

        await WithMemoryAsync(async () =>
        {
            Assert.Empty((await ReadAsync(await client.GetAsync(Solved))).EnumerateArray());
            await ObserveAsync(at.Workspace.OrgId);
            await ObserveAsync(at.Workspace.OrgId);

            var solved = Assert.Single((await ReadAsync(await client.GetAsync(Solved))).EnumerateArray().ToList());
            Assert.Equal("«Pulizie»: ho corretto un errore così: «Posso contattare prima Marco.»", solved.GetProperty("text").GetString());
            Assert.Equal(("solutions", "active", "Con la versione 2 le cose non sono peggiorate"), (solved.GetProperty("scope").GetString(), solved.GetProperty("status").GetString(), solved.GetProperty("source").GetString()));
            Assert.Equal(at.FlowId, solved.GetProperty("subject").GetProperty("id").GetGuid());

            using var english = Client(at.Workspace.OwnerId);
            english.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            Assert.Equal("“Pulizie”: I fixed a mistake like this: “I can contact Marco first.”", (await ReadAsync(await english.GetAsync(Solved)))[0].GetProperty("text").GetString());

            // The version in use already works that way: repeating it in every step would only cost.
            await using (var scope = Factory.Services.CreateAsyncScope())
            {
                Assert.Empty(await scope.ServiceProvider.GetRequiredService<IAgentMemory>().RecallAsync(
                    at.Workspace.OrgId, new AgentMemoryQuery(new AgentSubject(AgentSubjectTypes.Booking, at.Workspace.Booking.Id), at.FlowId, "Trova chi pulisce la casa"), CancellationToken.None));
            }

            var id = solved.GetProperty("id").GetGuid();
            await ProblemAsync(await client.PatchAsJsonAsync($"/api/agents/memory/{id}", new { text = "Altro" }), HttpStatusCode.UnprocessableEntity, "agent_memory_not_editable");
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/agents/memory/{id}")).StatusCode);
            Assert.Empty((await ReadAsync(await client.GetAsync(Solved))).EnumerateArray());
        });
    }

    [PostgresTheory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Observe_VersionConfirmed_WithTheMemoryOff_RemembersNothing(bool flag, bool chosen)
    {
        var at = await ProposedAsync();
        await ReadAsync(await Client(at.Workspace.OwnerId).PostAsync($"{Improvements}/{(await CandidatesAsync(at.Workspace.OrgId))[0].Id}/accept", null));
        await Factory.WithDbAsync(async db =>
        {
            await db.AgentCandidates.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.ObserveUntil, Now.AddMinutes(-1)));
            if (await db.AgentOrgSettings.IgnoreQueryFilters().FirstOrDefaultAsync(row => row.OrgId == at.Workspace.OrgId) is not { } settings)
                db.AgentOrgSettings.Add(settings = new AgentOrgSettings { OrgId = at.Workspace.OrgId, UpdatedAt = Now });
            settings.MemoryEnabled = chosen;
            await db.SaveChangesAsync();
        });

        await WithMemoryAsync(() => ObserveAsync(at.Workspace.OrgId), flag);

        Assert.Equal(AgentImprovementEndings.Confirmed, AgentImprovementResults.FromStored((await CandidatesAsync(at.Workspace.OrgId))[0].ResultsJson).Ending);
        Assert.Empty(await RowsAsync(db => db.AgentMemories.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId)));
    }

    private async Task WithMemoryAsync(Func<Task> work, bool on = true)
    {
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();
        var before = configuration["Features:AgentMemory"];
        configuration["Features:AgentMemory"] = on ? "true" : "false";
        try
        {
            await work();
        }
        finally
        {
            configuration["Features:AgentMemory"] = before;
        }
    }

    [PostgresFact]
    public async Task Retention_FlowDeleted_TakesItsLessonsAndCasesWithIt()
    {
        var at = await ProposedAsync();
        await Factory.WithDbAsync(db => db.AgentFlows.IgnoreQueryFilters().Where(row => row.Id == at.FlowId).ExecuteUpdateAsync(set => set.SetProperty(row => row.DeletedAt, Now)));

        await using (var scope = Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentLearningRetentionJob>().ExecuteAsync(CancellationToken.None);

        Assert.Empty(await LessonsAsync(at.Workspace.OrgId));
        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Empty(await RowsAsync(db => db.AgentTestCases.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId)));
    }

    [PostgresFact]
    public async Task Api_FlagOff_IsNotThere()
    {
        var workspace = await SeedAsync();
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();
        configuration["Features:AgentImprovement"] = "false";
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Client(workspace.OwnerId).GetAsync(Improvements)).StatusCode);
        }
        finally
        {
            configuration["Features:AgentImprovement"] = "true";
        }
    }
}
