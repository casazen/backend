using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>What the flows do on a connected site, and what a person does for them.</summary>
public class PortalWorkPostgresTests(PortalWorld world) : PortalTestBase(world)
{
    private static readonly string SubmitWithAmount = $$"""
        {
          "schema": 2,
          "goal": { "text": "La dichiarazione è presentata", "checks": ["steps.completed"] },
          "steps": [
            { "key": "conto", "kind": "agent", "agentName": "Conti", "tools": ["test.look"] },
            { "key": "invio", "kind": "browser", "target": "{{FakePortalCards.Key}}/{{FakePortalCards.Submit}}", "input": ["conto"] }
          ],
          "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 0, "onTransientError": "retryOnce", "onFailure": "stop" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """;

    [PostgresFact]
    public async Task Reading_ReturnsWhatTheSiteShowsWithoutThePeople()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace);

        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");
        var step = Assert.Single(await StepsAsync(run.Id), step => step.Kind == AgentStepKind.Browser);
        Assert.Equal((AgentStepOutcome.Ok, PortalReasons.ReadDone), (step.Outcome, step.ReasonCode));
        Assert.Contains(workspace.Property.Name, step.OutputJson!, StringComparison.Ordinal);
        Assert.Contains("[email] [cf]", step.OutputJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("ospite.prova@example.com", step.OutputJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("RSSMRA80A01H501U", step.OutputJson!, StringComparison.Ordinal);
        // The access of the check is still good: nobody signed in again.
        Assert.Equal(1, Portal.PasswordsReceived);
        Assert.Contains(await LogsAsync(id), log => log.RunId == run.Id && log.ReasonCode == PortalReasons.SessionReused);
        // The cookie of the site is a key to it as much as the password.
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password, Portal.OpenSessions.Single());
    }

    [PostgresFact]
    public async Task ExpiredAccess_IsMadeAgainOnce()
    {
        var workspace = await SeedHouseAsync();
        await ConnectAsync(workspace);
        Portal.ForgetSessions();

        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");
        Assert.Equal(2, Portal.PasswordsReceived);
    }

    [PostgresFact]
    public async Task Filing_IsConfirmedByAPersonProvedAndNeverSentTwice()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace);
        var flow = await ActiveFlowAsync(workspace, SubmitWithAmount);
        World.Model.WillFinish(workspace.OrgId, output: new { period = "2026-11", amount = "42.50" });

        var runId = await StartAsync(workspace, flow);
        var waiting = await RunAsync(workspace, runId);
        Assert.Equal(AgentRunStatus.WaitingPerson, waiting.Status);
        Assert.Equal(0, Portal.FilingsReceived);
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var done = await RunAsync(workspace, runId);

        Assert.True(done.Status == AgentRunStatus.Done, $"{done.Status} {done.StatusCode}");
        Assert.Equal("42.50", Portal.Filings["11"]);
        var step = (await StepsAsync(runId)).Last(step => step.Kind == AgentStepKind.Browser);
        Assert.Equal(PortalReasons.Submitted, step.ReasonCode);
        var receipt = await Client(workspace.OwnerId).GetAsync(await ReceiptOfAsync(workspace, runId));
        Assert.Equal((HttpStatusCode.OK, "application/pdf"), (receipt.StatusCode, receipt.Content.Headers.ContentType!.MediaType));
        Assert.StartsWith("%PDF-", await receipt.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(new DateTime(2027, 1, 16, 0, 0, 0, DateTimeKind.Utc), (await RowAsync(id)).NextNeededAt);

        World.Model.WillFinish(workspace.OrgId, output: new { period = "2026-11", amount = "42.50" });
        var again = await StartAsync(workspace, flow);
        await RunAsync(workspace, again);
        await AnswerAsync(workspace, again, AgentAnswerOptions.Approve);
        await RunAsync(workspace, again);
        Assert.Equal(PortalReasons.AlreadyDone, (await StepsAsync(again)).Last(step => step.Kind == AgentStepKind.Browser).ReasonCode);
        Assert.Equal(1, Portal.FilingsReceived);
    }

    [PostgresFact]
    public async Task Receipt_IsOpenedOnlyByWhoCanReadTheAgentsAndReachesItsHouses()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace, new
        {
            portalKey = FakePortalCards.Key,
            accessKind = "password",
            username = FakePortal.User,
            password = FakePortal.Password,
            propertyIds = new[] { workspace.Property.Id },
            allowedOperations = new[] { FakePortalCards.Read, FakePortalCards.File, FakePortalCards.Submit },
        });
        var receipt = await ReceiptOfAsync(workspace, (await FileAsync(workspace)).Id);
        Assert.StartsWith($"{Route}/{id}/receipts/", receipt, StringComparison.Ordinal);

        var here = await CollaboratorOfAsync(workspace, workspace.Property.Id);
        var elsewhere = await CollaboratorOfAsync(workspace, (await Factory.SeedPropertyAsync(workspace.OwnerId)).Id);
        var withoutRole = await OrgTeamHttp.SeedMemberRowAsync(Factory, workspace.OrgId, OrgRole.Collaborator);
        var other = await SeedAsync();

        Assert.Equal(HttpStatusCode.OK, (await Client(workspace.OwnerId).GetAsync(receipt)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client(here).GetAsync(receipt)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.CreateClient().GetAsync(receipt)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Factory.CreateAuthenticatedClient(withoutRole, "Guest").GetAsync(receipt)).StatusCode);

        // Who may not see it is told the same as for a receipt that never existed.
        var invented = receipt.Replace(id.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal);
        foreach (var userId in new[] { elsewhere, other.OwnerId })
            Assert.Equal(await RefusalAsync(userId, invented), await RefusalAsync(userId, receipt));
    }

    [PostgresFact]
    public async Task FilingTheSiteDoesNotShow_GoesToAPersonAndIsNotRepeated()
    {
        var workspace = await SeedHouseAsync();
        await ConnectAsync(workspace);
        Portal.LosesFilings = true;

        var run = await FileAsync(workspace);

        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.SubmitUncertain), (run.Status, run.StatusCode));
        await RunAsync(workspace, run.Id);
        Assert.Equal(1, Portal.FilingsReceived);
    }

    [PostgresFact]
    public async Task FilingTheSiteRefuses_IsSaidAsItIs()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace);
        Portal.RefusesFilings = true;

        var run = await FileAsync(workspace);

        Assert.NotEqual(AgentRunStatus.Done, run.Status);
        Assert.Equal(PortalReasons.SubmitRejected, (await StepsAsync(run.Id)).Last(step => step.Kind == AgentStepKind.Browser).ReasonCode);
        Assert.Contains(await LogsAsync(id), log => log is { Kind: PortalAccessLogKind.Submit, Outcome: PortalAccessOutcome.Rejected });
        Assert.Equal(1, Portal.FilingsReceived);
        // What was refused is the filing, not the access.
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
    }

    [PostgresFact]
    public async Task OperationNotAllowed_IsNotDone()
    {
        var workspace = await SeedHouseAsync();
        await ConnectAsync(workspace, new { portalKey = FakePortalCards.Key, accessKind = "password", username = FakePortal.User, password = FakePortal.Password, allowedOperations = new[] { FakePortalCards.File } });

        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.OperationNotAllowed), (run.Status, run.StatusCode));
    }

    [PostgresFact]
    public async Task FileOfAnotherKind_IsNotKept()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, new { portalKey = FakePortalCards.Key, accessKind = "password", username = FakePortal.User, password = FakePortal.Password, allowedOperations = new[] { FakePortalCards.File, FakePortalCards.Program } });
        await World.RunJobsAsync();

        var checks = (await GetAsync(workspace, id)).GetProperty("report").GetProperty("checks").EnumerateArray().ToDictionary(check => Text(check, "operation")!);
        Assert.True(checks[FakePortalCards.File].GetProperty("ok").GetBoolean());
        Assert.False(checks[FakePortalCards.Program].GetProperty("ok").GetBoolean());
        Assert.StartsWith("Il file del sito non è del tipo atteso", Text(checks[FakePortalCards.Program], "reason"), StringComparison.Ordinal);
        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Program));
        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.FileRejected), (run.Status, run.StatusCode));
    }

    [PostgresFact]
    public async Task OneAccessOfThePerson_LetsEveryFlowGoOn()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());
        await SignInByHandAsync(client, id);
        await World.RunJobsAsync();
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        Portal.ForgetSessions();

        var first = await StartOnAsync(workspace, FakePortalCards.Read);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, first)).Status);
        var second = await StartOnAsync(workspace, FakePortalCards.Read);
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(workspace, second)).Status);
        var question = await WaitOfAsync(first);
        Assert.Equal((AgentWaitKind.PersonalAccess, PortalReasons.AccessNeeded), (question.Kind, question.Code));
        Assert.Contains(BrowserStepExecutor.AccessInput, question.QuestionJson!, StringComparison.Ordinal);
        Assert.Equal(PortalReasons.AccessShared, (await WaitOfAsync(second)).Code);

        await SignInByHandAsync(client, id);

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, first)).Status);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, second)).Status);
        Assert.Equal(2, Portal.PasswordsReceived);
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password);
    }

    [PostgresFact]
    public async Task PersonWhoIsBusy_IsAskedAgainTheNextMorning()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());
        await SignInByHandAsync(client, id);
        await World.RunJobsAsync();
        Portal.ForgetSessions();
        var runId = await StartOnAsync(workspace, FakePortalCards.Read);
        await RunAsync(workspace, runId);

        await AnswerAsync(workspace, runId, BrowserStepExecutor.Later);
        var postponed = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Waiting, postponed.Status);
        var wait = await WaitOfAsync(runId);
        Assert.Equal((AgentWaitKind.Time, PortalReasons.AccessPostponed), (wait.Kind, wait.Code));
        Assert.InRange(wait.WakeAt!.Value - Now, TimeSpan.FromHours(6), TimeSpan.FromHours(35));

        // Whoever signs in before then lets it go on all the same.
        await SignInByHandAsync(client, id);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
    }

    [PostgresFact]
    public async Task CodeThatDoesNotArrive_IsAskedToThePerson()
    {
        var workspace = await SeedHouseAsync();
        Portal.Code = "260418";
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();
        await SendMailAsync(Text(await GetAsync(workspace, id), "codeEmail")!, FakePortalCards.CodeSender, "Codice 260418");
        await World.RunJobsAsync();
        Portal.ForgetSessions();

        var runId = await StartOnAsync(workspace, FakePortalCards.Read);
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(workspace, runId)).Status);
        Assert.Equal((AgentWaitKind.Event, PortalReasons.CodeAwaited), ((await WaitOfAsync(runId)).Kind, (await WaitOfAsync(runId)).Code));
        Factory.Clock.Advance(TimeSpan.FromMinutes(3.5));
        await SweepAsync();
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        Assert.Contains(BrowserStepExecutor.CodeInput, (await WaitOfAsync(runId)).QuestionJson!, StringComparison.Ordinal);
        Assert.Equal(2, Portal.PasswordsReceived);

        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/code", new { code = "260418" }));

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Assert.Equal(2, Portal.PasswordsReceived);
        await AssertNothingLeakedAsync(workspace, id, "260418");
    }

    [PostgresFact]
    public async Task AssistedPage_IsSeenOnlyByWhoOpenedIt()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());
        var other = await SeedAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);

        var session = await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/assisted-session", new { width = 390, height = 700 }));
        Assert.Equal(("open", FakePortal.Host), (Text(session, "state"), Text(session, "host")));
        var frame = await client.GetAsync(Text(session, "url"));
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (frame.StatusCode, frame.Content.Headers.ContentType!.MediaType));
        Assert.True(frame.Headers.CacheControl!.NoStore);

        Assert.Equal(HttpStatusCode.NotFound, (await Client(other.OwnerId).GetAsync(Text(session, "url"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await Client(colleague).GetAsync(Text(session, "url"))).StatusCode);
        Assert.Equal("portal_input_invalid", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/assisted-session/input", new { kind = "state" }), HttpStatusCode.UnprocessableEntity));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Route}/{id}/assisted-session")).StatusCode);
        Assert.Equal("ended", Text(await ReadAsync(await client.GetAsync($"{Route}/{id}/assisted-session")), "state"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Text(session, "url"))).StatusCode);
    }

    [PostgresFact]
    public async Task Revoke_DeletesAtOnceWhatWasEntrustedAndKeepsTheHistory()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await ConnectAsync(workspace);
        Assert.NotNull((await RowAsync(id)).SecretCipher);

        await ReadAsync(await client.PostAsync($"{Route}/{id}/revoke", null));

        var row = await RowAsync(id);
        Assert.Equal((PortalConnectionStatus.Revoked, null, null, null), (row.Status, row.SecretCipher, row.SessionCipher, row.SessionExpiresAt));
        Assert.Contains((await ReadAsync(await client.GetAsync($"{Route}/{id}/accesses"))).EnumerateArray(), entry => Text(entry, "reasonCode") == PortalReasons.Revoked && Text(entry, "text")!.Length > 0);
        Assert.Equal(PortalReasons.Revoked, await CodeOfAsync(await client.PostAsync($"{Route}/{id}/test", null), HttpStatusCode.Conflict));
        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.NotConnected), (run.Status, run.StatusCode));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Route}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Route}/{id}")).StatusCode);
    }

    [PostgresFact]
    public async Task Connection_OfAnotherOrganization_DoesNotExist()
    {
        var workspace = await SeedHouseAsync();
        var other = await SeedAsync();
        var id = await ConnectAsync(workspace);
        var stranger = Client(other.OwnerId);

        Assert.Empty((await ReadAsync(await stranger.GetAsync(Route))).EnumerateArray());
        foreach (var call in new[]
                 {
                     () => stranger.GetAsync($"{Route}/{id}"), () => stranger.GetAsync($"{Route}/{id}/accesses"), () => stranger.PostAsync($"{Route}/{id}/test", null),
                     () => stranger.PostAsync($"{Route}/{id}/revoke", null), () => stranger.DeleteAsync($"{Route}/{id}"), () => stranger.PostAsync($"{Route}/{id}/assisted-session", null),
                     () => stranger.PatchAsJsonAsync($"{Route}/{id}", new { label = "Mio" }), () => stranger.PostAsJsonAsync($"{Route}/{id}/code", new { code = "123456" }),
                     () => stranger.GetAsync($"{Route}/{id}/receipts/ricevuta.pdf"),
                 })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await call()).StatusCode);
        }

        // Their flow does not find it either.
        var run = await RunAsync(other, await StartOnAsync(other, FakePortalCards.Read));
        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.NotConnected), (run.Status, run.StatusCode));
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
    }

    [PostgresFact]
    public async Task Creation_WithSomethingWrong_IsRefusedAndKeepsNothing()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var other = await SeedAsync();
        var refused = new (object Input, string Code)[]
        {
            (new { portalKey = "sconosciuto", accessKind = "password" }, PortalReasons.PortalUnknown),
            (new { portalKey = "ross1000-lombardia", accessKind = "password" }, PortalReasons.NotVerified),
            (new { portalKey = FakePortalCards.Key, accessKind = "cie" }, "portal_access_invalid"),
            (new { portalKey = FakePortalCards.Key, accessKind = "spidAutomatic", username = "a", password = "b" }, "portal_consent_required"),
            (new { portalKey = FakePortalCards.Key, accessKind = "otpEmail", username = "a", password = "b" }, "portal_consent_required"),
            (new { portalKey = FakePortalCards.Key, accessKind = "otpApp", username = "a", password = "b", otpSecret = "corta", consentTextVersion = PortalConsent.CodesVersion }, "portal_totp_invalid"),
            (new { portalKey = FakePortalCards.Key, accessKind = "password", propertyIds = new[] { other.Property.Id } }, "portal_houses_invalid"),
            (new { portalKey = FakePortalCards.Key, accessKind = "password", allowedOperations = new[] { "tutto" } }, PortalReasons.OperationUnknown),
            (new { portalKey = FakePortalCards.Key, accessKind = "password", delegateUserId = other.OwnerId }, "portal_delegate_invalid"),
        };

        foreach (var (input, code) in refused)
            Assert.Equal(code, await CodeOfAsync(await client.PostAsJsonAsync(Route, input), code == "portal_access_invalid" ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity));

        Assert.Empty((await ReadAsync(await client.GetAsync(Route))).EnumerateArray());
    }

    [PostgresFact]
    public async Task Request_IsShownThenSentAndRemembered()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);

        var draft = await ReadAsync(await client.PostAsJsonAsync($"{Route}/credential-request", new { portalKey = FakePortalCards.Key, send = false }));
        Assert.Equal((false, "ufficio@example.com", 1), (draft.GetProperty("sent").GetBoolean(), Text(draft, "to"), draft.GetProperty("houses").GetInt32()));
        Assert.Contains(workspace.Property.Name, Text(draft, "body")!, StringComparison.Ordinal);
        Assert.Empty((await ReadAsync(await client.GetAsync(Route))).EnumerateArray());

        var sent = await ReadAsync(await client.PostAsJsonAsync($"{Route}/credential-request", new { portalKey = FakePortalCards.Key, send = true }));
        Assert.True(sent.GetProperty("sent").GetBoolean());
        var known = Assert.Single((await ReadAsync(await client.GetAsync(Route))).EnumerateArray());
        Assert.Equal(("draft", PortalReasons.CredentialsRequested), (Text(known, "status"), Text(known, "lastErrorCode")));
    }

    [PostgresFact]
    public async Task Reminder_ComesBeforeTheDayAndOnce()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());
        await SignInByHandAsync(Client(workspace.OwnerId), id);
        await World.RunJobsAsync();
        await SetNextAsync(id, Factory.Clock.TodayInRome().AddDays(10));
        await RemindAsync();
        Assert.Empty(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AccessNeeded));

        await SetNextAsync(id, Factory.Clock.TodayInRome().AddDays(2));
        await RemindAsync();
        await RemindAsync();

        Assert.Single(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AccessNeeded));
    }

    [PostgresFact]
    public async Task Reminder_ForWhoWantsNoCounter_DoesNotRing()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());
        await SignInByHandAsync(Client(workspace.OwnerId), id);
        await World.RunJobsAsync();
        await SilenceAsync(workspace);

        await SetNextAsync(id, Factory.Clock.TodayInRome().AddDays(2));
        await RemindAsync();

        Assert.Empty(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AccessNeeded));
    }

    [PostgresFact]
    public async Task Reminder_FollowsTheDayInItaly()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());
        await SignInByHandAsync(Client(workspace.OwnerId), id);
        await World.RunJobsAsync();
        var over = Factory.Clock.TodayInRome().AddDays(1);
        // In Italy the day after has already begun.
        Factory.Clock.SetUtcNow(new DateTimeOffset(over, TimeSpan.Zero).AddHours(23).AddMinutes(30));

        await SetNextAsync(id, over);
        await RemindAsync();

        Assert.NotEqual(over, (await RowAsync(id)).NextNeededAt);
        Assert.Empty(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AccessNeeded));

        await SetNextAsync(id, over.AddDays(1));
        await RemindAsync();

        Assert.Equal(over.AddDays(1), (await RowAsync(id)).NextNeededAt);
        Assert.Single(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AccessNeeded));
    }

    [PostgresFact]
    public async Task ExpiredAccess_IsForgotten()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace);
        var before = (await RowAsync(id)).SessionCipher!;
        Factory.Clock.Advance(TimeSpan.FromMinutes(21));

        await RemindAsync();

        var after = (await RowAsync(id)).SessionCipher;
        // What was found by the check stays, the access does not.
        Assert.NotEqual(before, after);
        Assert.True((after?.Length ?? 0) < before.Length);
        Assert.Equal(JsonValueKind.Object, (await GetAsync(workspace, id)).GetProperty("report").ValueKind);
    }

    /// <summary>The address the app finds among the proofs of the run.</summary>
    private async Task<string> ReceiptOfAsync(Workspace workspace, Guid runId)
    {
        var run = await ReadAsync(await Client(workspace.OwnerId).GetAsync($"/api/agents/runs/{runId}"));
        var proofs = run.GetProperty("steps").EnumerateArray().SelectMany(step => step.GetProperty("proof").EnumerateArray());
        return Text(Assert.Single(proofs, proof => Text(proof, "kind") == PortalTool.ReceiptEvidence), "url")!;
    }

    private async Task<string> RefusalAsync(string userId, string address)
    {
        var problem = await ReadAsync(await Client(userId).GetAsync(address), HttpStatusCode.NotFound);
        return string.Join('\n', problem.EnumerateObject().Where(member => member.Name is not ("traceId" or "instance")).Select(member => member.ToString()));
    }

    private async Task<string> CollaboratorOfAsync(Workspace workspace, Guid propertyId)
    {
        var userId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(member => member.UserId == userId);
            member.PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = userId, PropertyId = propertyId });
            await db.SaveChangesAsync();
        });
        return userId;
    }

    private async Task<AgentRun> FileAsync(Workspace workspace)
    {
        World.Model.WillFinish(workspace.OrgId, output: new { period = "2026-11", amount = "42.50" });
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, SubmitWithAmount));
        await RunAsync(workspace, runId);
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        return await RunAsync(workspace, runId);
    }

    /// <summary>As the screen does: opens the page, sends what the person types and looks until they are in.</summary>
    private static async Task SignInByHandAsync(HttpClient client, Guid id)
    {
        var path = $"{Route}/{id}/assisted-session";
        Assert.Equal("open", Text(await ReadAsync(await client.PostAsync(path, null)), "state"));
        foreach (var (kind, value) in new[] { ("key", "Tab"), ("type", FakePortal.User), ("key", "Tab"), ("type", FakePortal.Password), ("key", "Enter") })
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"{path}/input", new { kind, value })).StatusCode);

        for (var look = 0; look < 40; look++)
        {
            if (Text(await ReadAsync(await client.GetAsync(path)), "state") == "signedIn")
                return;
            await Task.Delay(250);
        }

        Assert.Fail("The site never let the person in.");
    }

    private Task SetNextAsync(Guid id, DateTime next) => Factory.WithDbAsync(async db =>
    {
        var row = await db.PortalConnections.IgnoreQueryFilters().SingleAsync(connection => connection.Id == id);
        row.NextNeededAt = DateTime.SpecifyKind(next, DateTimeKind.Utc);
        row.SessionExpiresAt = Now.AddMinutes(-1);
        await db.SaveChangesAsync();
    });

    private async Task RemindAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.GetServiceOrCreateInstance<PortalReminderJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);
    }
}
