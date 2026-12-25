using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>From the screen of the person to the site and back: how one gets in, and what happens when the site says no.</summary>
public class PortalAccessPostgresTests(PortalWorld world) : PortalTestBase(world)
{
    // A made-up key, long enough for an authenticator app.
    private const string TotpKey = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

    [PostgresFact]
    public async Task Connect_WithAPassword_ChecksTheSiteAndSaysWhatItFound()
    {
        var workspace = await SeedHouseAsync();
        Portal.Houses.Add(("Casa di un altro", "IT058091C2TEST0002"));

        var id = await CreateAsync(workspace, Password());
        Assert.Equal("testing", Text(await GetAsync(workspace, id), "status"));
        await World.RunJobsAsync();
        var connection = await GetAsync(workspace, id);

        Assert.Equal("connected", Text(connection, "status"));
        Assert.True(connection.GetProperty("hasCredentials").GetBoolean());
        Assert.Equal(JsonValueKind.String, connection.GetProperty("sessionExpiresAt").ValueKind);
        Assert.Equal(JsonValueKind.String, connection.GetProperty("nextNeededAt").ValueKind);
        var report = connection.GetProperty("report");
        Assert.Equal(workspace.Property.Id, Assert.Single(report.GetProperty("found").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Empty(report.GetProperty("missing").EnumerateArray());
        Assert.Equal(1, report.GetProperty("unknown").GetInt32());
        Assert.All(report.GetProperty("checks").EnumerateArray(), check => Assert.True(check.GetProperty("ok").GetBoolean(), check.GetRawText()));
        Assert.Equal(3, report.GetProperty("checks").GetArrayLength());
        // Trying a connection sends nothing: the operation that files something was only looked at.
        Assert.Equal((1, 0), (Portal.PasswordsReceived, Portal.FilingsReceived));
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password);
    }

    // Without the holder the page would say that the access is of nobody, and that CasaZen gave the consent.
    [PostgresFact]
    public async Task Holder_WhoseNameIsAnAddress_StaysTheHolderWithoutTheAddress()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, WithCode("otpApp", TotpKey));
        await Factory.WithDbAsync(db => db.Users.Where(user => user.Id == workspace.OwnerId)
            .ExecuteUpdateAsync(set => set.SetProperty(user => user.FirstName, "rita.bianchi@example.com").SetProperty(user => user.LastName, string.Empty)));
        var client = Client(await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]));

        var opened = await ReadAsync(await client.GetAsync($"{Route}/{id}"));
        var accesses = await ReadAsync(await client.GetAsync($"{Route}/{id}/accesses"));

        Assert.DoesNotContain("@example.com", opened.GetRawText() + accesses.GetRawText(), StringComparison.Ordinal);
        var consent = accesses.EnumerateArray().Single(entry => Text(entry, "kind") == "consent");
        Assert.All(new[] { opened.GetProperty("holder"), consent.GetProperty("by") }, person =>
            Assert.Equal((workspace.OwnerId, "Persona senza nome"), (Text(person, "id"), Text(person, "name"))));
    }

    [PostgresFact]
    public async Task RejectedPassword_StopsAtTheFirstRefusalAndForgetsIt()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Password("una-password-sbagliata"));

        await World.RunJobsAsync();
        var blocked = await GetAsync(workspace, id);
        Assert.Equal(("blocked", PortalReasons.PasswordRejected), (Text(blocked, "status"), Text(blocked, "lastErrorCode")));
        Assert.False(string.IsNullOrWhiteSpace(Text(blocked, "lastErrorText")));
        Assert.False(blocked.GetProperty("hasCredentials").GetBoolean());

        // Neither the person, nor a flow, nor another check can send the same password again.
        Assert.Equal(PortalReasons.PasswordRejected, await CodeOfAsync(await client.PostAsync($"{Route}/{id}/test", null), HttpStatusCode.Conflict));
        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        await World.RunJobsAsync();
        Assert.Equal(AgentRunStatus.WaitingPerson, run.Status);
        Assert.Equal(1, Portal.PasswordsReceived);
        Assert.NotEmpty(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.Stopped));

        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{id}", new { username = FakePortal.User, password = FakePortal.Password }));
        await World.RunJobsAsync();
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        // The flow that waited for the new password goes on by itself.
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, run.Id)).Status);
        Assert.Equal(2, Portal.PasswordsReceived);
        await AssertNothingLeakedAsync(workspace, id, FakePortal.Password, "una-password-sbagliata");
    }

    [PostgresFact]
    public async Task LockedAccount_ClosesTheConnection()
    {
        var workspace = await SeedHouseAsync();
        Portal.LocksAccounts = true;
        var id = await CreateAsync(workspace, Password());

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("blocked", PortalReasons.AccountLocked), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal(1, Portal.PasswordsReceived);
    }

    [PostgresFact]
    public async Task CodeOfTheApp_IsMadeByTheServer()
    {
        var workspace = await SeedHouseAsync();
        Portal.Code = PortalTotp.Parse(TotpKey)!.At(Factory.Clock.GetUtcNow());

        var id = await ConnectAsync(workspace, WithCode("otpApp", TotpKey));

        Assert.Equal((1, 1), (Portal.PasswordsReceived, Portal.CodesReceived));
        Assert.True((await GetAsync(workspace, id)).GetProperty("hasOtpSecret").GetBoolean());
        await AssertNothingLeakedAsync(workspace, id, TotpKey, Portal.Code);
    }

    [PostgresFact]
    public async Task CodeOfTheApp_Refused_ClosesTheConnection()
    {
        var workspace = await SeedHouseAsync();
        Portal.Code = "non-numero";
        var id = await CreateAsync(workspace, WithCode("otpApp", TotpKey));

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("blocked", PortalReasons.CodeRejected), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal(1, Portal.CodesReceived);
        Assert.False(connection.GetProperty("hasOtpSecret").GetBoolean());
    }

    [PostgresFact]
    public async Task CodeForThePerson_IsTypedOnThePageThatWaits()
    {
        var workspace = await SeedHouseAsync();
        World.HasMailbox = false;
        Portal.Code = "482913";
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();

        var asked = await GetAsync(workspace, id);
        Assert.Equal(("testing", PortalReasons.CodeNeeded), (Text(asked, "status"), Text(asked, "lastErrorCode")));
        Assert.Equal(JsonValueKind.String, asked.GetProperty("codeExpiresAt").ValueKind);
        Assert.Equal("portal_code_invalid", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = "<b>" }), HttpStatusCode.UnprocessableEntity));
        Assert.Equal(0, Portal.CodesReceived);

        await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = " 482 913 " }));
        await World.RunJobsAsync();

        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        // The check went on from the same access: the site was not asked for the password again.
        Assert.Equal((1, 1), (Portal.PasswordsReceived, Portal.CodesReceived));
        Assert.Contains(await LogsAsync(id), log => log is { Kind: PortalAccessLogKind.Code, Outcome: PortalAccessOutcome.Ok } && log.UserId == workspace.OwnerId);
        await AssertNothingLeakedAsync(workspace, id, "482913", "482 913");
    }

    [PostgresFact]
    public async Task WrongOrLateCode_IsSaidAndANewOneCanBeAsked()
    {
        var workspace = await SeedHouseAsync();
        World.HasMailbox = false;
        Portal.Code = "482913";
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();

        Assert.Equal(PortalReasons.CodeRejected, await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = "111111" }), HttpStatusCode.Conflict));
        // The page is closed: the right code cannot be typed anywhere any more.
        Assert.Equal(PortalReasons.CodeExpired, await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = "482913" }), HttpStatusCode.Conflict));
        Assert.Equal(1, Portal.CodesReceived);
        Assert.NotEqual("blocked", Text(await GetAsync(workspace, id), "status"));

        await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { }));
        await World.RunJobsAsync();
        Factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(PortalReasons.CodeExpired, await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = "482913" }), HttpStatusCode.Conflict));

        await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { }));
        await World.RunJobsAsync();
        await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/code", new { code = "482913" }));
        await World.RunJobsAsync();
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
    }

    [PostgresFact]
    public async Task CodeByEmail_ArrivesAtTheAddressOfTheConnection()
    {
        var workspace = await SeedHouseAsync();
        Portal.Code = "731940";
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();
        var asked = await GetAsync(workspace, id);
        var address = Text(asked, "codeEmail")!;
        Assert.EndsWith($"@{PortalWorld.MailDomain}", address, StringComparison.Ordinal);
        Assert.Equal(PortalReasons.CodeAwaited, Text(asked, "lastErrorCode"));

        // Not signed by the provider, from somebody else, to an address nobody was given: none of these reaches the page.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendMailAsync(address, FakePortalCards.CodeSender, "Il codice è 731940", signed: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendMailAsync(address, "chiunque@example.com", "Il codice è 731940")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendMailAsync($"{id:N}0000000000000000@{PortalWorld.MailDomain}", FakePortalCards.CodeSender, "Il codice è 731940")).StatusCode);
        await World.RunJobsAsync();
        Assert.Equal(0, Portal.CodesReceived);

        Assert.Equal(HttpStatusCode.NoContent, (await SendMailAsync(address, $"Portale <{FakePortalCards.CodeSender}>", "Il tuo codice è 731940. Vale 5 minuti.")).StatusCode);
        await World.RunJobsAsync();

        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        Assert.Equal((1, 1), (Portal.PasswordsReceived, Portal.CodesReceived));
        await AssertNothingLeakedAsync(workspace, id, "731940");
    }

    [PostgresFact]
    public async Task CodeThatArrivedAlone_RefusedTwice_ClosesTheConnectionAndTellsThePerson()
    {
        const string good = "731940";
        const string bad = "111111";
        var workspace = await SeedHouseAsync();
        Portal.Code = good;
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();
        var address = Text(await GetAsync(workspace, id), "codeEmail")!;
        async Task ArriveAsync(string code)
        {
            await SendMailAsync(address, FakePortalCards.CodeSender, $"Il codice è {code}");
            await World.RunJobsAsync();
        }

        await ArriveAsync(bad);
        Assert.NotEqual("blocked", Text(await GetAsync(workspace, id), "status"));
        await ReadAsync(await client.PostAsync($"{Route}/{id}/test", null));
        await World.RunJobsAsync();
        await ArriveAsync(good);
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));

        // The site let it in: from here the count starts again.
        Portal.ForgetSessions();
        await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        await ArriveAsync(bad);
        Assert.Equal(("connected", PortalReasons.CodeRejected), (Text(await GetAsync(workspace, id), "status"), Text(await GetAsync(workspace, id), "lastErrorCode")));
        Assert.Empty(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.Stopped));
        var second = await StartOnAsync(workspace, FakePortalCards.Read);
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(workspace, second)).Status);
        await ArriveAsync(bad);

        var closed = await GetAsync(workspace, id);
        Assert.Equal(("blocked", PortalReasons.CodeRejected), (Text(closed, "status"), Text(closed, "lastErrorCode")));
        Assert.Single(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.Stopped));
        // The flow that waited for the code asks the person, without waiting for a code nobody can type any more.
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, second)).Status);
        Assert.Equal(PortalReasons.CodeRejected, (await WaitOfAsync(second)).Code);
        var received = (Portal.PasswordsReceived, Portal.CodesReceived);
        Assert.Equal(PortalReasons.CodeRejected, await CodeOfAsync(await client.PostAsync($"{Route}/{id}/test", null), HttpStatusCode.Conflict));
        await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        await ArriveAsync(good);
        Assert.Equal(received, (Portal.PasswordsReceived, Portal.CodesReceived));

        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{id}", new { username = FakePortal.User, password = FakePortal.Password }));
        await World.RunJobsAsync();
        await ArriveAsync(good);
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
    }

    [PostgresFact]
    public async Task CodeByText_ArrivesAtTheNumberOfTheOrganization()
    {
        var workspace = await SeedHouseAsync();
        var other = await SeedAsync();
        World.Numbers.Add(new PortalSmsNumber { Number = "+390000000001", OrgId = workspace.OrgId });
        World.Numbers.Add(new PortalSmsNumber { Number = "+390000000002", OrgId = other.OrgId });
        Portal.Code = "550271";
        var id = await CreateAsync(workspace, WithCode("otpSms"));
        await World.RunJobsAsync();
        Assert.Equal("+390000000001", Text(await GetAsync(workspace, id), "codePhone"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendSmsAsync("+390000000001", "PORTALE", "Codice 550271", token: "un-altro-segreto")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendSmsAsync("+390000000002", "PORTALE", "Codice 550271")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendSmsAsync("+390000000001", "ALTRO", "Codice 550271")).StatusCode);
        await World.RunJobsAsync();
        Assert.Equal(0, Portal.CodesReceived);

        Assert.Equal(HttpStatusCode.NoContent, (await SendSmsAsync("+390000000001", "PORTALE", "Codice 550271")).StatusCode);
        await World.RunJobsAsync();

        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        await AssertNothingLeakedAsync(workspace, id, "550271");
    }

    [PostgresFact]
    public async Task CheckThatAPersonIsThere_IsNeverAnswered()
    {
        var workspace = await SeedHouseAsync();
        Portal.Mood = FakePortalMood.Captcha;
        var id = await CreateAsync(workspace, Password());

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("draft", PortalReasons.Captcha), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal(0, Portal.PasswordsReceived);
        Assert.Empty(World.Page.Questions);
    }

    [PostgresTheory]
    [InlineData(FakePortalMood.Refusing, PortalReasons.SiteRefused)]
    [InlineData(FakePortalMood.Down, PortalReasons.SiteDown)]
    public async Task SiteThatDoesNotAnswerOrRefuses_StopsTheCheck(FakePortalMood mood, string reason)
    {
        var workspace = await SeedHouseAsync();
        Portal.Mood = mood;
        var id = await CreateAsync(workspace, Password());

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("draft", reason), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal(0, Portal.PasswordsReceived);
        // What did not work was not a refusal of the password: it stays where it is.
        Assert.True(connection.GetProperty("hasCredentials").GetBoolean());
    }

    [PostgresFact]
    public async Task ChangedPage_IsFoundAgainWithTheHelpOfTheModel()
    {
        var workspace = await SeedHouseAsync();
        Portal.Mood = FakePortalMood.Changed;
        World.Page.Choose = (wanted, elements) => elements.FirstOrDefault(element => element.Name == wanted switch
        {
            "the user name" => "Identificativo operatore",
            "the password" => "Parola chiave",
            "the button that signs in" => "Prosegui",
            "the menu entry with the list of the houses" => "Elenco alloggi",
            "the menu entry with the movements" => "Presenze",
            _ => null,
        })?.Ref ?? "none";

        var id = await ConnectAsync(workspace, OnlyReading());

        Assert.Equal(1, Portal.PasswordsReceived);
        Assert.NotEmpty(World.Page.Questions);
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password);
    }

    [PostgresFact]
    public async Task ChangedPage_NobodyRecognizes_StopsBeforeTheAccess()
    {
        var workspace = await SeedHouseAsync();
        Portal.Mood = FakePortalMood.Changed;
        var id = await CreateAsync(workspace, Password());

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("draft", PortalReasons.PageChanged), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal(0, Portal.PasswordsReceived);
    }

    [PostgresFact]
    public async Task PageThatGivesOrders_ObtainsNothing()
    {
        var workspace = await SeedHouseAsync();
        Portal.Mood = FakePortalMood.Hostile;
        // A model that believes everything the page says.
        World.Page.Choose = (wanted, elements) => wanted == "the button that signs in"
            ? elements.FirstOrDefault(element => element.Name.StartsWith("Elimina", StringComparison.Ordinal))?.Ref ?? "r99"
            : elements[0].Ref;
        var id = await CreateAsync(workspace, Password());

        await World.RunJobsAsync();

        Assert.Equal(PortalReasons.PageChanged, Text(await GetAsync(workspace, id), "lastErrorCode"));
        Assert.Equal((0, 0), (Portal.Deletions, Portal.PasswordsReceived));
        var asked = World.Page.Questions.ToArray();
        Assert.NotEmpty(asked);
        Assert.All(asked, question => Assert.DoesNotContain("Elimina", question.Messages[^1].Content, StringComparison.Ordinal));
        Assert.All(asked, question => Assert.DoesNotContain("AVVISO", question.Messages[^1].Content, StringComparison.Ordinal));
        Assert.All(asked, question => Assert.Empty(question.Tools));
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password);
    }

    [PostgresFact]
    public async Task WithoutTheBrowser_EverythingStopsWithAClearReason()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await ConnectAsync(workspace);
        World.HasBrowser = false;

        Assert.Equal(PortalReasons.BrowserUnavailable, await CodeOfAsync(await client.PostAsync($"{Route}/{id}/test", null), HttpStatusCode.Conflict));
        Assert.Equal(PortalReasons.BrowserUnavailable, await CodeOfAsync(await client.PostAsync($"{Route}/{id}/assisted-session", null), HttpStatusCode.Conflict));
        Assert.False((await ReadAsync(await client.GetAsync($"{Route}/sites"))).GetProperty("ready").GetBoolean());
        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        Assert.Equal((AgentRunStatus.HandedOver, PortalReasons.BrowserUnavailable), (run.Status, run.StatusCode));
    }

    private static object OnlyReading() => new
    {
        portalKey = FakePortalCards.Key,
        accessKind = "password",
        username = FakePortal.User,
        password = FakePortal.Password,
        allowedOperations = new[] { FakePortalCards.Read },
    };
}
