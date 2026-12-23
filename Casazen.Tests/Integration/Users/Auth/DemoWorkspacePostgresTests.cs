using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading.Channels;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Hubs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Users.Auth;

public class DemoWorkspacePostgresTests
{
    private const string List = "/api/users/me/workspaces";
    private const string Negotiate = NotificationsHub.Path + "/negotiate?negotiateVersion=1";

    [PostgresFact]
    public async Task SameJwt_ConcurrentRequests_KeepClaimsAndFilteredQueriesSeparate()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        var token = app.Token();
        using var primary = app.Client(token);
        using var demo = app.Client(token, app.Demo);
        await Task.WhenAll(CheckAsync(primary, true), CheckAsync(demo, false));
        await CheckAsync(primary, true);

        async Task CheckAsync(HttpClient client, bool main)
        {
            using var response = await client.GetAsync(List);
            response.EnsureSuccessStatusCode();
            var choices = await response.Content.ReadFromJsonAsync<DemoWorkspaces.Choice[]>();
            var sub = main ? DemoWorkspaceFactory.Subject : app.Profile;
            Assert.Equal(sub, Header("Subject"));
            Assert.Equal(sub, Header("Visible"));
            Assert.Equal((main ? app.Primary : app.Demo).ToString(), Header("Tenant"));
            Assert.Equal(main ? "Admin,Supplier" : "PropertyOwner", Header("Roles"));
            if (main)
            {
                Assert.Equal([new(app.Primary, "Primary", true), new(app.Demo, "Demo", false)], choices!);
            }
            else
            {
                Assert.Empty(choices!);
                Assert.Equal(new[] { "sub", ClaimTypes.NameIdentifier, ClaimTypes.Role }.Order(), Header("Claims").Split(','));
            }

            string Header(string name) => string.Join(",", response.Headers.GetValues("X-Test-" + name));
        }
    }

    [PostgresFact]
    public async Task InvalidJwtOrUnlinkedSelection_CannotFallBackToPrimary()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        var token = app.Token();
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{List}?access_token={token}")).StatusCode);
        var invalid = new[] { app.Token(wrongKey: true), app.Token(audience: "other"), app.Token(issuer: "https://other.test/"), app.Token(expired: true) };
        foreach (var jwt in invalid)
        {
            using var client = app.Client(jwt);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
        }
        foreach (var id in new[] { app.Primary, app.Foreign, Guid.NewGuid() })
        {
            using var client = app.Client(token, id);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
        }
        using var primary = app.Client(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await primary.PostAsync($"{Negotiate}&demoWorkspace=bad", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await primary.PostAsync($"{Negotiate}&demoWorkspace={app.Demo}&demoWorkspace={app.Demo}", null)).StatusCode);
        using var ambiguous = app.Client(token, app.Foreign);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ambiguous.PostAsync($"{Negotiate}&demoWorkspace={app.Demo}", null)).StatusCode);
    }

    [PostgresFact]
    public async Task ChangedOwnerRole_DisabledOrganizationAndDeletedMembership_AreReadFromPostgres()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        using var client = app.Client(app.Token(), app.Demo);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(List)).StatusCode);

        await app.ChangeAsync(async db => (await db.OrgMembers.SingleAsync(m => m.UserId == app.Profile)).Role = OrgRole.Admin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
        await app.ChangeAsync(async db =>
        {
            (await db.OrgMembers.SingleAsync(m => m.UserId == app.Profile)).Role = OrgRole.Owner;
            (await db.Orgs.SingleAsync(o => o.Id == app.Primary)).IsActive = false;
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
        await app.ChangeAsync(async db => (await db.Orgs.SingleAsync(o => o.Id == app.Primary)).IsActive = true);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(List)).StatusCode);
        await app.ChangeAsync(async db => db.OrgMembers.Remove(await db.OrgMembers.SingleAsync(m => m.UserId == app.Profile)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
    }

    [PostgresFact]
    public async Task LocalProfile_CannotBeUsedAsAnExternalSubject()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        using var client = app.Client(app.Token(app.Profile));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
    }

    [PostgresFact]
    public async Task SupplierOrganization_CannotBeSelectedAsAHostTenant()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        await app.ChangeAsync(async db => (await db.Orgs.SingleAsync(o => o.Id == app.Demo)).OrgType = OrgType.Supplier);
        using var client = app.Client(app.Token(), app.Demo);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
    }

    [PostgresFact]
    public async Task CachedSupplierLink_CannotEnrichTheLocalPrincipal()
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        await app.ChangeAsync(async db => (await db.Users.SingleAsync(u => u.Id == app.Profile)).SupplierOrgId = app.Foreign);
        using var client = app.Client(app.Token(), app.Demo);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List)).StatusCode);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var cache = scope.ServiceProvider.GetRequiredService<IUserAuthorizationSnapshotStore>();
            Assert.Equal(app.Foreign, (await cache.GetAsync(app.Profile)).SupplierOrgId);
        }
        await app.ChangeAsync(async db => (await db.Users.SingleAsync(u => u.Id == app.Profile)).SupplierOrgId = null);
        using var response = await client.GetAsync(List);
        response.EnsureSuccessStatusCode();
        Assert.Equal("PropertyOwner", Assert.Single(response.Headers.GetValues("X-Test-Roles")));
    }

    [PostgresFact]
    public async Task DisabledFeature_RejectsSelectionButKeepsOrdinaryJwt()
    {
        await using var app = new DemoWorkspaceFactory(enabled: false);
        await app.SeedAsync();
        using var client = app.Client(app.Token());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(Negotiate, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync($"{Negotiate}&demoWorkspace={app.Demo}", null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Demo-Workspace", app.Demo.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/users/me")).StatusCode);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerRevoked_SameTokenLosesHttpAndRealtimeAccess(bool revokePrimary)
    {
        await using var app = new DemoWorkspaceFactory();
        await app.SeedAsync();
        var token = app.Token();
        using var client = app.Client(token, app.Demo);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(List)).StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var primary = Connect(app, token, null);
        await using var demo = Connect(app, token, app.Demo);
        var mainEvents = Subscribe(primary);
        var demoEvents = Subscribe(demo);
        await Task.WhenAll(primary.StartAsync(ct), demo.StartAsync(ct));
        // An invocation completes after OnConnectedAsync, so both groups are ready before publishing.
        foreach (var hub in new[] { primary, demo })
            await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("NoClientMethods", ct));

        var notifications = app.Services.GetRequiredService<IInAppNotificationPublisher>();
        var alerts = app.Services.GetRequiredService<IPopupAlertPublisher>();
        var hubContext = app.Services.GetRequiredService<IHubContext<NotificationsHub>>();
        await notifications.PublishAsync(DemoWorkspaceFactory.Subject, "primary", null, ct);
        await PublishDemoAsync();
        Assert.Equal("primary", await mainEvents.ReadAsync(ct));
        Assert.Equal("demo", await demoEvents.ReadAsync(ct));
        Assert.Equal("popup", await demoEvents.ReadAsync(ct));

        var revoked = revokePrimary ? DemoWorkspaceFactory.Subject : app.Profile;
        await app.ChangeAsync(async db =>
            (await db.OrgMembers.SingleAsync(m => m.UserId == revoked, ct)).Status = OrgMemberStatus.Deactivated);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(List, ct)).StatusCode);
        using var reconnect = app.Client(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await reconnect.PostAsync($"{Negotiate}&demoWorkspace={app.Demo}", null, ct)).StatusCode);
        if (!revokePrimary)
            Assert.Single((await reconnect.GetFromJsonAsync<DemoWorkspaces.Choice[]>(List, ct))!);

        await PublishDemoAsync();
        // A marker on each ordered stream proves absence without sleeping or relying on a timeout.
        await hubContext.Clients.All.SendAsync("marker", ct);
        Assert.Equal("marker", await demoEvents.ReadAsync(ct));
        Assert.Equal("marker", await mainEvents.ReadAsync(ct));

        async Task PublishDemoAsync()
        {
            await notifications.PublishAsync(app.Profile, "demo", null, ct);
            await alerts.PublishAsync(app.Profile, Guid.NewGuid(), AlertType.CheckInPending, "Booking", Guid.NewGuid(), AlertUrgency.Normal, ct);
        }
    }

    private static HubConnection Connect(DemoWorkspaceFactory app, string token, Guid? workspace)
    {
        var path = $"http://localhost{NotificationsHub.Path}?access_token={token}";
        if (workspace.HasValue)
            path += $"&demoWorkspace={workspace}";
        return new HubConnectionBuilder().WithUrl(path, options =>
        {
            options.SkipNegotiation = true;
            options.Transports = HttpTransportType.WebSockets;
            options.WebSocketFactory = async (context, ct) =>
                await app.Server.CreateWebSocketClient().ConnectAsync(context.Uri, ct);
        }).Build();
    }

    private static ChannelReader<string> Subscribe(HubConnection hub)
    {
        var events = Channel.CreateUnbounded<string>();
        hub.On<NotificationsChangedMessage>(NotificationsHub.ChangedMethod, value => { events.Writer.TryWrite(value.Type!); });
        hub.On<PopupAlertMessage>(NotificationsHub.AlertMethod, _ => { events.Writer.TryWrite("popup"); });
        hub.On("marker", () => { events.Writer.TryWrite("marker"); });
        return events.Reader;
    }
}
