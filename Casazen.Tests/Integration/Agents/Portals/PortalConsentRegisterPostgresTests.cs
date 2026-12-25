using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>Who allowed what, with which words and until when: it is there also when the connection is not.</summary>
public sealed class PortalConsentRegisterPostgresTests(PortalWorld world) : PortalTestBase(world)
{
    private const int ProofDays = 3650;

    [PostgresFact]
    public async Task Connection_ThatIsDeleted_LeavesTheConsentAndItsEnd()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        var given = Now;
        Factory.Clock.Advance(TimeSpan.FromDays(3));
        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{id}", new { username = FakePortal.User, password = FakePortal.Password, consentTextVersion = PortalConsent.CodesVersion }));
        Factory.Clock.Advance(TimeSpan.FromDays(4));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Route}/{id}")).StatusCode);

        var register = await RegisterAsync(id);

        await Factory.WithDbAsync(async db => Assert.False(await db.PortalConnections.IgnoreQueryFilters().AnyAsync(connection => connection.Id == id)));
        Assert.Equal([PortalConsentAct.Given, PortalConsentAct.Given, PortalConsentAct.Withdrawn], register.Select(row => row.Act));
        Assert.Equal([given, given.AddDays(3), given.AddDays(7)], register.Select(row => row.At));
        Assert.All(register, row => Assert.Equal(
            (workspace.OrgId, FakePortalCards.Key, PortalAccessKind.OtpEmail, workspace.OwnerId, PortalConsent.CodesVersion, null),
            (row.OrgId, row.PortalKey, row.AccessKind, row.UserId, row.TextVersion, row.EndedByUserId)));
    }

    [PostgresFact]
    public async Task Colleague_WhoTakesOverOrRevokes_EndsTheConsentOfTheOther()
    {
        var workspace = await SeedHouseAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var id = await CreateAsync(workspace, WithCode("otpEmail"));

        ADayLater();
        await ReadAsync(await Client(colleague).PatchAsJsonAsync($"{Route}/{id}", new { username = FakePortal.User, password = FakePortal.Password, consentTextVersion = PortalConsent.CodesVersion }));
        ADayLater();
        await ReadAsync(await Client(workspace.OwnerId).PostAsync($"{Route}/{id}/revoke", null));

        Assert.Equal(
            [
                (workspace.OwnerId, PortalConsentAct.Given, null),
                (workspace.OwnerId, PortalConsentAct.Withdrawn, colleague),
                (colleague, PortalConsentAct.Given, null),
                (colleague, PortalConsentAct.Withdrawn, workspace.OwnerId),
            ],
            (await RegisterAsync(id)).Select(row => (row.UserId, row.Act, row.EndedByUserId)));
    }

    [PostgresFact]
    public async Task Password_NeedsNoConsentAndEndsTheOneOfTheCodes()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var shared = await CreateAsync(workspace, Password());
        var id = await CreateAsync(workspace, WithCode("otpEmail"));

        ADayLater();
        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{id}", new { accessKind = "password", username = FakePortal.User, password = FakePortal.Password }));

        Assert.Empty(await RegisterAsync(shared));
        Assert.Equal([(PortalConsentAct.Given, PortalAccessKind.OtpEmail), (PortalConsentAct.Withdrawn, PortalAccessKind.OtpEmail)], (await RegisterAsync(id)).Select(row => (row.Act, row.AccessKind)));
    }

    [PostgresFact]
    public async Task Work_OnTheSite_WritesNothingInTheRegister()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace, WithCode("otpApp", "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP"));

        await RunAsync(workspace, await StartOnAsync(workspace, FakePortalCards.Read));

        Assert.Equal([PortalConsentAct.Given], (await RegisterAsync(id)).Select(row => row.Act));
    }

    [PostgresFact]
    public async Task Member_WhoLeaves_EndsTheirConsentToo()
    {
        var workspace = await SeedHouseAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var id = await CreateAsync(workspace with { OwnerId = colleague }, Assisted());
        await ReadAsync(await Client(colleague).PostAsJsonAsync($"{Route}/{id}/spid-consent", new
        {
            consentTextVersion = PortalConsent.SpidVersion,
            isMine = true,
            provider = FakePortalCards.Provider,
            username = FakePortal.SpidUser,
            password = FakePortal.SpidPassword,
        }));

        ADayLater();
        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IOrgMembershipService>().RemoveAsync(colleague);
            return true;
        });

        Assert.Equal(
            [(colleague, PortalConsentAct.Given, PortalConsent.SpidVersion, null), (colleague, PortalConsentAct.Withdrawn, PortalConsent.SpidVersion, null)],
            (await RegisterAsync(id)).Select(row => (row.UserId, row.Act, row.TextVersion, row.EndedByUserId)));
    }

    [PostgresFact]
    public async Task Proof_IsKeptForTheSetTimeAfterTheEndAndNeverLessThanTheConsent()
    {
        var workspace = await SeedHouseAsync();
        var client = Client(workspace.OwnerId);
        var active = await CreateAsync(workspace, WithCode("otpEmail"));
        var over = await CreateAsync(workspace, WithCode("otpEmail"));
        ADayLater();
        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{over}", new { accessKind = "password", username = FakePortal.User, password = FakePortal.Password }));

        Factory.Clock.Advance(TimeSpan.FromDays(ProofDays - 1));
        await TidyUpAsync();
        Assert.Equal(2, (await RegisterAsync(over)).Count);

        // Given again: the new consent stands, only what ended long ago goes.
        await ReadAsync(await client.PatchAsJsonAsync($"{Route}/{over}", new { accessKind = "otpEmail", username = FakePortal.User, password = FakePortal.Password, consentTextVersion = PortalConsent.CodesVersion }));
        Factory.Clock.Advance(TimeSpan.FromDays(2));
        await TidyUpAsync();

        Assert.Equal([PortalConsentAct.Given], (await RegisterAsync(over)).Select(row => row.Act));
        Assert.Equal([PortalConsentAct.Given], (await RegisterAsync(active)).Select(row => row.Act));
    }

    [PostgresFact]
    public async Task Register_IsReadOnlyByItsOrganization()
    {
        var (workspace, other) = (await SeedHouseAsync(), await SeedHouseAsync());
        var id = await CreateAsync(workspace, WithCode("otpEmail"));

        Task<int> SeenByAsync(Guid orgId) => InOrgAsync(orgId, services => services.GetRequiredService<AppDbContext>().PortalConsentRecords.CountAsync(row => row.ConnectionId == id));

        Assert.Equal((1, 0), (await SeenByAsync(workspace.OrgId), await SeenByAsync(other.OrgId)));
    }

    private void ADayLater() => Factory.Clock.Advance(TimeSpan.FromDays(1));

    /// <summary>Who takes the place of another ends that consent in the same moment: the end comes first.</summary>
    private async Task<List<PortalConsentRecord>> RegisterAsync(Guid id)
    {
        List<PortalConsentRecord> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.PortalConsentRecords.IgnoreQueryFilters().AsNoTracking().Where(row => row.ConnectionId == id).ToListAsync());
        return [.. rows.OrderBy(row => row.At).ThenByDescending(row => row.Act)];
    }

    private async Task TidyUpAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.GetServiceOrCreateInstance<PortalReminderJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);
    }
}
