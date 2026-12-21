using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Infrastructure.External.Meta;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Integration;

public class MetaSocialAuthorizeUrlPostgresTests
{
    private static MetaSocialOptions Settings(string configId) => new()
    {
        AppId = FakeGraph.AppId,
        AppSecret = FakeGraph.AppSecret,
        ConfigId = configId,
        ApiVersion = "v27.0",
        RedirectUri = MetaSocialFactory.RedirectUri,
    };

    [PostgresTheory]
    [InlineData("778899", false, "reauthenticate")]
    [InlineData("778899", true, "rerequest")]
    [InlineData("", false, "reauthenticate")]
    [InlineData("", true, "rerequest")]
    public async Task StartAsync_FirstConnectionConfirmsTheAccount_ReconnectAsksOnlyForThePermissions(string configId, bool reconnect,
        string authType)
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = new OrgEntity { Name = "Host", Slug = "meta-" + Guid.NewGuid().ToString("N")[..6] };
        db.Add(org);
        await db.SaveChangesAsync();
        var options = Options.Create(Settings(configId));
        var graph = new MetaGraphClient(new HttpClient(new FakeGraph()), options, NullLogger<MetaGraphClient>.Instance);
        var connector = new MetaSocialConnector(db, graph, options, TimeProvider.System, NullLogger<MetaSocialConnector>.Instance);

        var url = new Uri(await connector.StartAsync(new HostScope(org.Id), "host", null, reconnect, CancellationToken.None));

        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("https://www.facebook.com/v27.0/dialog/oauth", url.GetLeftPart(UriPartial.Path));
        Assert.Equal(authType, query["auth_type"].ToString());
        if (configId.Length > 0)
        {
            Assert.Equal(configId, query["config_id"].ToString());
            Assert.False(query.ContainsKey("scope"));
        }
        else
        {
            Assert.Equal(MetaSocialOptions.DefaultScopes, query["scope"].ToString());
            Assert.False(query.ContainsKey("config_id"));
        }
    }
}
