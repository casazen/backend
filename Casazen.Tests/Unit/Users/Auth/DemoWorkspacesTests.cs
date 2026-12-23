using System.Security.Claims;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Users.Auth;

public class DemoWorkspacesTests
{
    [Theory]
    [InlineData("Staging", "demo:", "workspace:")]
    [InlineData("Production", "workspace:", "demo:")]
    public async Task Only_active_linked_owners_can_open_their_workspace_without_inheriting_platform_roles(
        string environment, string prefix, string excludedPrefix)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        const string sub = "auth0|test";
        var primary = new Casazen.Core.Entities.Org { Name = "Primary", Slug = "primary" };
        var demo = new Casazen.Core.Entities.Org { Name = "Demo", Slug = "demo" };
        var local = $"{prefix}{sub}:{demo.Id}";
        var excluded = new Casazen.Core.Entities.Org { Name = "Excluded", Slug = "excluded" };
        foreach (var (org, id) in new[] { (primary, sub), (demo, local), (excluded, $"{excludedPrefix}{sub}:{excluded.Id}") })
        {
            db.Orgs.Add(org);
            db.Users.Add(new User { Id = id, OrgId = org.Id, Role = UserRole.PropertyOwner });
            db.OrgMembers.Add(new OrgMember { UserId = id, OrgId = org.Id, Role = OrgRole.Owner });
        }
        await db.SaveChangesAsync();
        var flags = new Mock<IFeatureFlags>();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns(environment);
        await using var services = new ServiceCollection().AddSingleton(host.Object).AddSingleton(db).AddSingleton(flags.Object).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var actor = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, sub), new Claim(ClaimTypes.Role, "Admin")], "Bearer"));
        Assert.Same(actor, await DemoWorkspaces.ResolveAsync(http, actor));
        http.Request.Headers["X-Demo-Workspace"] = demo.Id.ToString();
        Assert.Null(await DemoWorkspaces.ResolveAsync(http, actor));
        flags.Setup(f => f.IsEnabled(FeatureFlags.DemoWorkspaces)).Returns(true);
        Assert.Empty(await DemoWorkspaces.ListAsync(services, "auth0|other", default));
        var options = await DemoWorkspaces.ListAsync(services, sub, default);
        Assert.Equal([primary.Id, demo.Id], options.Select(o => o.Id));
        http.Request.Headers["X-Demo-Workspace"] = excluded.Id.ToString();
        Assert.Null(await DemoWorkspaces.ResolveAsync(http, actor));
        http.Request.Headers["X-Demo-Workspace"] = demo.Id.ToString();
        var profile = await DemoWorkspaces.ResolveAsync(http, actor);
        Assert.Equal(local, profile?.FindFirst("sub")?.Value);
        Assert.False(profile!.IsInRole("Admin"));
        Assert.Null(await DemoWorkspaces.ResolveAsync(http, profile));
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        Assert.True(await DemoWorkspaces.CanPublishAsync(scopes, local, default));
        http.Request.Headers["X-Demo-Workspace"] = Guid.NewGuid().ToString();
        Assert.Null(await DemoWorkspaces.ResolveAsync(http, actor));
        http.Request.Headers["X-Demo-Workspace"] = demo.Id.ToString();
        (await db.Users.SingleAsync(u => u.Id == sub)).IsActive = false;
        await db.SaveChangesAsync();
        Assert.False(await DemoWorkspaces.CanPublishAsync(scopes, local, default));
        Assert.Null(await DemoWorkspaces.ResolveAsync(http, actor));
    }
}
