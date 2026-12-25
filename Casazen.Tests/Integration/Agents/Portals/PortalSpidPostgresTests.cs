using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>«Pensaci tu» with the identity of a person: only after their yes, with a notice every time, and until they say stop.</summary>
public class PortalSpidPostgresTests(PortalWorld world) : PortalTestBase(world)
{
    private const string Number = "+390000000009";

    private static object Consent(string? version = PortalConsent.SpidVersion, bool isMine = true, string provider = FakePortalCards.Provider, string? password = FakePortal.SpidPassword) =>
        new { consentTextVersion = version, isMine, provider, username = FakePortal.SpidUser, password };

    [PostgresFact]
    public async Task Default_IsThatThePersonSignsIn()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());

        var connection = await GetAsync(workspace, id);
        var sites = await ReadAsync(await Client(workspace.OwnerId).GetAsync($"{Route}/sites"));

        Assert.Equal(("assisted", JsonValueKind.Null), (Text(connection, "accessKind"), connection.GetProperty("consentAt").ValueKind));
        Assert.Equal(PortalConsent.SpidVersion, Text(sites.GetProperty("consents").GetProperty("spid"), "version"));
        Assert.True(Text(sites.GetProperty("consents").GetProperty("spid"), "text")!.Length > 200);
        Assert.True(sites.GetProperty("spidReady").GetBoolean());
        // Of the real providers none is offered until somebody has tried it with their own identity.
        Assert.Equal([FakePortalCards.Provider], sites.GetProperty("spidProviders").EnumerateArray().Where(provider => provider.GetProperty("automatic").GetBoolean()).Select(provider => Text(provider, "key")!));
    }

    [PostgresFact]
    public async Task Consent_IsExplicitPersonalAndOfTheTextShown()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());

        Assert.Equal("portal_consent_required", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent(version: "spid-2020-01-01")), HttpStatusCode.UnprocessableEntity));
        Assert.Equal("portal_consent_required", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent(isMine: false)), HttpStatusCode.UnprocessableEntity));
        Assert.Equal("portal_spid_not_automatic", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent(provider: "poste")), HttpStatusCode.UnprocessableEntity));
        Assert.Equal("portal_credentials_missing", await CodeOfAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent(password: "")), HttpStatusCode.UnprocessableEntity));

        Assert.Null((await RowAsync(id)).SecretCipher);
        Assert.Equal(0, Portal.PasswordsReceived);
    }

    [PostgresFact]
    public async Task Access_WithTheIdentity_IsDoneToldAndStopped()
    {
        var workspace = await SeedHouseAsync();
        World.Numbers.Add(new PortalSmsNumber { Number = Number, OrgId = workspace.OrgId });
        // The use of an identity is told also to who turned the other notices off.
        await SilenceAsync(workspace);
        Portal.Code = "905137";
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());

        var agreed = await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent()));
        Assert.Equal(("spidAutomatic", PortalConsent.SpidVersion), (Text(agreed, "accessKind"), Text(agreed, "consentTextVersion")));
        Assert.Equal(JsonValueKind.String, agreed.GetProperty("consentAt").ValueKind);
        Assert.Equal(workspace.OwnerId, Text(agreed.GetProperty("holder"), "id"));
        await World.RunJobsAsync();
        await SendSmsAsync(Number, "IDENTITA", "Codice di accesso 905137");
        await World.RunJobsAsync();

        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        Assert.Single(await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AutomaticAccess));
        Portal.ForgetSessions();
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read))).Status);
        await SendSmsAsync(Number, "IDENTITA", "Codice di accesso 905137");
        await World.RunJobsAsync();
        // Every access rings, not only the first one.
        Assert.Equal(2, (await BellsAsync(workspace.OwnerId, PortalNotificationTypes.AutomaticAccess)).Count);
        await AssertNothingLeakedAsync(workspace, id, FakePortal.SpidUser, FakePortal.SpidPassword, "905137");
        Assert.NotNull((await RowAsync(id)).SecretCipher);

        var stopped = await ReadAsync(await client.DeleteAsync($"{Route}/{id}/spid-consent"));

        Assert.Equal(("assisted", JsonValueKind.Null, false), (Text(stopped, "accessKind"), stopped.GetProperty("consentAt").ValueKind, stopped.GetProperty("hasCredentials").GetBoolean()));
        var row = await RowAsync(id);
        Assert.Equal((null, null, null), (row.SecretCipher, row.SessionCipher, row.SessionExpiresAt));
        var before = Portal.PasswordsReceived;
        await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));
        Assert.Equal(before, Portal.PasswordsReceived);
        var history = (await ReadAsync(await client.GetAsync($"{Route}/{id}/accesses"))).EnumerateArray().Select(entry => Text(entry, "kind")).ToList();
        Assert.Contains("consent", history);
        Assert.Contains("revoke", history);
        Assert.Contains("login", history);
    }

    [PostgresFact]
    public async Task ApprovalOnThePhone_IsLeftToThePerson()
    {
        var workspace = await SeedHouseAsync();
        World.Numbers.Add(new PortalSmsNumber { Number = Number, OrgId = workspace.OrgId });
        Portal.SpidWantsApp = true;
        var id = await CreateAsync(workspace, Assisted());
        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent()));

        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("draft", PortalReasons.AccessNeeded), (Text(connection, "status"), Text(connection, "lastErrorCode")));
        Assert.Equal((1, 0), (Portal.PasswordsReceived, Portal.CodesReceived));
    }

    [PostgresFact]
    public async Task RefusedIdentity_IsForgottenAtOnce()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());
        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent(password: "sbagliata-di-sicuro")));

        await World.RunJobsAsync();
        await World.RunJobsAsync();

        var connection = await GetAsync(workspace, id);
        Assert.Equal(("blocked", PortalReasons.PasswordRejected, false), (Text(connection, "status"), Text(connection, "lastErrorCode"), connection.GetProperty("hasCredentials").GetBoolean()));
        Assert.Equal(1, Portal.PasswordsReceived);
        await AssertNothingLeakedAsync(workspace, id, "sbagliata-di-sicuro");
    }

    [PostgresFact]
    public async Task HolderWhoLeft_IsNotUsedAnyMore()
    {
        var workspace = await SeedHouseAsync();
        World.Numbers.Add(new PortalSmsNumber { Number = Number, OrgId = workspace.OrgId });
        Portal.Code = "905137";
        var id = await CreateAsync(workspace, Assisted());
        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent()));
        await World.RunJobsAsync();
        await SendSmsAsync(Number, "IDENTITA", "Codice di accesso 905137");
        await World.RunJobsAsync();
        Portal.ForgetSessions();
        await Factory.WithDbAsync(async db =>
        {
            var row = db.PortalConnections.Single(connection => connection.Id == id);
            row.HolderUserId = "auth0|chi-non-c-e-piu";
            row.SessionExpiresAt = null;
            await db.SaveChangesAsync();
        });
        var before = Portal.PasswordsReceived;

        await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.Equal(before, Portal.PasswordsReceived);
        // Nor can a colleague widen or take over the yes of somebody else.
        Assert.Equal("portal_not_holder", await CodeOfAsync(await Client(workspace.OwnerId).PatchAsJsonAsync($"{Route}/{id}", new { allowedOperations = new[] { FakePortalCards.Submit } }), HttpStatusCode.Forbidden));
        Assert.Equal("portal_not_holder", await CodeOfAsync(await Client(workspace.OwnerId).PostAsync($"{Route}/{id}/assisted-session", null), HttpStatusCode.Forbidden));
    }

    [PostgresTheory]
    [InlineData(PortalAccessKind.SpidAutomatic)]
    [InlineData(PortalAccessKind.Assisted)]
    public async Task HolderWhoLeft_WithTheirAccessStillOpen_IsNotUsedAnyMore(PortalAccessKind kind)
    {
        var workspace = await SeedHouseAsync();
        var id = await SignedInAsync(workspace, kind);
        await Factory.WithDbAsync(async db =>
        {
            db.PortalConnections.Single(connection => connection.Id == id).HolderUserId = "auth0|chi-non-c-e-piu";
            await db.SaveChangesAsync();
        });
        var before = (Portal.PasswordsReceived, Row: await RowAsync(id));
        Assert.True(before.Row.SessionExpiresAt > Now);

        var run = await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.NotEqual(AgentRunStatus.Done, run.Status);
        Assert.DoesNotContain(await LogsAsync(id), log => log.RunId == run.Id && log.Outcome == PortalAccessOutcome.Ok);
        var after = await RowAsync(id);
        // Their access is thrown away, not only left aside.
        Assert.Equal((null, before.PasswordsReceived), (after.SessionExpiresAt, Portal.PasswordsReceived));
    }

    [PostgresTheory]
    [InlineData(PortalAccessKind.SpidAutomatic, true)]
    [InlineData(PortalAccessKind.SpidAutomatic, false)]
    [InlineData(PortalAccessKind.Assisted, true)]
    public async Task Member_WhoLeaves_TakesTheirIdentityAway(PortalAccessKind kind, bool removed)
    {
        var workspace = await SeedHouseAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var id = await SignedInAsync(workspace with { OwnerId = colleague }, kind);
        // The password of a site is of the organization: it stays when who typed it goes.
        var shared = await CreateAsync(workspace with { OwnerId = colleague }, Password());

        await InOrgAsync(workspace.OrgId, async services =>
        {
            var team = services.GetRequiredService<IOrgMembershipService>();
            if (removed)
                await team.RemoveAsync(colleague);
            else
                await team.DeactivateAsync(colleague);
            return true;
        });

        var row = await RowAsync(id);
        Assert.Equal((PortalConnectionStatus.Revoked, null, null, null, null), (row.Status, row.SecretCipher, row.SessionCipher, row.SessionExpiresAt, row.ConsentAt));
        Assert.Contains(await LogsAsync(id), log => log is { Kind: PortalAccessLogKind.Revoke, ReasonCode: PortalReasons.Revoked });
        Assert.NotNull((await RowAsync(shared)).SecretCipher);
    }

    [PostgresFact]
    public async Task Consent_OfAColleague_IsNotInherited()
    {
        var workspace = await SeedHouseAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        var given = await RowAsync(id);
        var secrets = new { username = FakePortal.User, password = FakePortal.Password };

        Assert.Equal("portal_consent_required", await CodeOfAsync(await Client(colleague).PatchAsJsonAsync($"{Route}/{id}", secrets), HttpStatusCode.UnprocessableEntity));
        var untouched = await RowAsync(id);
        Assert.Equal((workspace.OwnerId, given.ConsentAt), (untouched.HolderUserId, untouched.ConsentAt));

        await ReadAsync(await Client(workspace.OwnerId).PatchAsJsonAsync($"{Route}/{id}", secrets));
        await ReadAsync(await Client(colleague).PatchAsJsonAsync($"{Route}/{id}", new { secrets.username, secrets.password, consentTextVersion = PortalConsent.CodesVersion }));

        Assert.Equal(colleague, (await RowAsync(id)).HolderUserId);
        // Every yes is in the history, also the ones given while changing the password.
        Assert.Equal([workspace.OwnerId, workspace.OwnerId, colleague], (await LogsAsync(id)).Where(log => log.Kind == PortalAccessLogKind.Consent).Select(log => log.UserId!));
    }

    /// <summary>Connected with the identity of the person of the workspace, whose access is still open.</summary>
    private async Task<Guid> SignedInAsync(Workspace workspace, PortalAccessKind kind)
    {
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, Assisted());
        if (kind == PortalAccessKind.Assisted)
        {
            await SignInByHandAsync(client, id);
        }
        else
        {
            World.Numbers.Add(new PortalSmsNumber { Number = Number, OrgId = workspace.OrgId });
            Portal.Code = "905137";
            await ReadAsync(await client.PostAsJsonAsync($"{Route}/{id}/spid-consent", Consent()));
            await World.RunJobsAsync();
            await SendSmsAsync(Number, "IDENTITA", "Codice di accesso 905137");
        }

        await World.RunJobsAsync();
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        return id;
    }
}
