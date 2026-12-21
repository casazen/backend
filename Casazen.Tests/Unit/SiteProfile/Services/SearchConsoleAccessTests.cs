using System.Net;
using System.Net.Http.Json;
using Casazen.Core.SiteProfile.Options;
using Casazen.Infrastructure.SiteProfile.Services.SearchConsole;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.SiteProfile.Services;

public class SearchConsoleAccessTests
{
    private const string Scope = "https://www.googleapis.com/auth/webmasters.readonly";

    [Fact]
    public async Task PartialOAuthNeverFallsBackToAnotherIdentity()
    {
        var config = new SearchConsoleOptions { Property = "sc-domain:example.test", ClientEmail = "test", PrivateKey = "fixture" };
        Assert.True(config.Configured);
        config.OAuthClientId = "id";
        Assert.False(config.Configured);
        using var access = new SearchConsoleAccess(Options.Create(config), Mock.Of<IHttpClientFactory>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.GetTokenAsync(default));
    }

    [Theory]
    [InlineData(Scope, 3600, true)]
    [InlineData(Scope, 30, false)]
    [InlineData("https://www.googleapis.com/auth/webmasters", 3600, false)]
    [InlineData(Scope + " openid", 3600, false)]
    [InlineData(null, 3600, false)]
    public async Task OnlyCachesValidReadOnlyTokens(string? scope, int seconds, bool valid)
    {
        var config = new SearchConsoleOptions
        {
            Property = "sc-domain:example.test",
            OAuthClientId = "id",
            OAuthClientSecret = "secret",
            OAuthRefreshToken = "fixture+test",
        };
        var clients = new Mock<IHttpClientFactory>();
        using var handler = new RefreshHandler(scope, seconds);
        clients.Setup(x => x.CreateClient(nameof(SearchConsoleAccess))).Returns(() => new HttpClient(handler, false));
        using var access = new SearchConsoleAccess(Options.Create(config), clients.Object);
        if (valid)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => access.GetTokenAsync(default)));
            Assert.All(results, result => Assert.Equal("example", result));
            Assert.Equal(1, handler.Calls);
        }
        else
        {
            for (var i = 0; i < 2; i++)
                await Assert.ThrowsAsync<InvalidOperationException>(() => access.GetTokenAsync(default));
            Assert.Equal(2, handler.Calls);
        }
    }

    private sealed class RefreshHandler(string? scope, int seconds) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.AbsoluteUri);
            var form = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("refresh_token=fixture%2Btest", form);
            Assert.Contains("grant_type=refresh_token", form);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = "example", token_type = "Bearer", expires_in = seconds, scope }),
            };
        }
    }
}
