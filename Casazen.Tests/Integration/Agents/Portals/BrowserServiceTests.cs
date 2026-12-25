using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The service of the isolated browser as the API sees it, with a real Chromium in front of the made-up site.</summary>
public sealed class BrowserServiceTests : IAsyncLifetime
{
    private static readonly PortalExpectation[] Inside = [new("in", [new PortalLocator(PortalLocatorKinds.Role, "link", "Esci")])];

    private FakePortal _portal = null!;

    private BrowserService _service = null!;

    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _portal = await FakePortal.StartAsync();
        _service = await BrowserService.StartAsync(_portal, ("Browser:MaxSessions", "2"));
        _client = _service.Client();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _service.DisposeAsync();
        await _portal.DisposeAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("una-chiave-sbagliata-ma-lunga-abbastanza")]
    public async Task Open_WithoutTheKey_IsRefused(string? key)
    {
        using var stranger = _service.Client(key);

        var response = await stranger.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("Portale.Test")]
    [InlineData("portale.test:8080")]
    [InlineData("*.test")]
    public async Task Open_WithAnAddressThatIsNotTheNameOfASite_IsRefused(string host)
    {
        var response = await _client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session(secretHosts: [], hosts: [host]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SignIn_TypesTheSecretsAndNeverSaysThem()
    {
        var session = await BrowserHome();

        var outline = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Outline));
        await FillAsync(session, "Nome utente", FakePortal.User, PortalSecretKinds.User);
        await FillAsync(session, "Password", FakePortal.Password, PortalSecretKinds.Password);
        var typed = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Outline));
        await ActAsync(session, Click("button", "Accedi"));
        var inside = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = Inside });

        Assert.Contains(outline.Outline!.Items, item => item is { Role: "textbox", Name: "Password", Type: "password" });
        Assert.DoesNotContain(FakePortal.Password, JsonSerializer.Serialize(typed), StringComparison.Ordinal);
        Assert.DoesNotContain(FakePortal.User, JsonSerializer.Serialize(typed), StringComparison.Ordinal);
        Assert.Equal("in", inside.Matched);
        Assert.Equal(1, _portal.PasswordsReceived);
        Assert.DoesNotContain(_service.Logs, line => line.Contains(FakePortal.Password, StringComparison.Ordinal) || line.Contains(session, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Secret_OnASiteOrInAFieldNotMeantForIt_IsNotTyped()
    {
        var elsewhere = await BrowserHome(BrowserService.Session(secretHosts: []));
        Assert.Equal(PortalBrowserErrors.SecretNotAllowed, (await FillAsync(elsewhere, "Password", FakePortal.Password, PortalSecretKinds.Password, ok: false)).Error);

        var here = await BrowserHome();
        // A password in clear on the screen, and a value nobody declared as a secret in the field of the password.
        Assert.Equal(PortalBrowserErrors.SecretNotAllowed, (await FillAsync(here, "Nome utente", FakePortal.Password, PortalSecretKinds.Password, ok: false)).Error);
        Assert.Equal(PortalBrowserErrors.SecretNotAllowed, (await FillAsync(here, "Password", "ciao", null, ok: false)).Error);
    }

    [Fact]
    public async Task InternalNetwork_CannotBeReached()
    {
        var session = await BrowserHome();
        foreach (var address in new[] { $"http://127.0.0.1:{_portal.Port}/segreto", "http://169.254.169.254/latest/meta-data", "https://casazen.railway.internal/", "file:///etc/passwd", "https://example.com/" })
        {
            var reply = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = address });
            Assert.Equal((false, PortalBrowserErrors.HostNotAllowed), (reply.Ok, reply.Error));
        }

        // The site itself sends the browser there.
        var sent = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/dentro", TimeoutMs = 4000 });
        var seen = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Outline));

        Assert.False(sent.Ok);
        Assert.Equal(PortalBrowserErrors.HostNotAllowed, sent.Error);
        Assert.Null(seen.Outline);
        Assert.Equal(0, _portal.InsideHits);
    }

    [Fact]
    public async Task Download_KeepsOnlyWhatWasAskedFor()
    {
        var session = await SignedInAsync();
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/movimenti" });

        var list = await ActAsync(session, Download("Scarica elenco", "csv"));
        var wrongKind = await ActAsync(session, Download("Scarica elenco", "pdf"));
        var program = await ActAsync(session, Download("Scarica programma", "csv"));
        var tooBig = await ActAsync(session, Download("Scarica elenco", "csv") with { MaxBytes = 5 });

        Assert.True(list.Ok, list.Error);
        Assert.Equal("text/csv", list.File!.ContentType);
        Assert.Equal("mese;arrivi\n11;12\n", Encoding.UTF8.GetString(list.File.Content));
        Assert.All(new[] { wrongKind, program, tooBig }, reply => Assert.Equal((false, PortalBrowserErrors.DownloadRejected), (reply.Ok, reply.Error)));
        Assert.All(new[] { wrongKind, program, tooBig }, reply => Assert.Null(reply.File));
    }

    [Fact]
    public async Task Table_IsReadAsRows()
    {
        _portal.Houses.Add(("Casa Prova", "IT058091C2TEST0001"));
        var session = await SignedInAsync();
        await ActAsync(session, Click("link", "Strutture"));

        var table = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Table) { Target = [new PortalLocator(PortalLocatorKinds.Role, "table")] });

        Assert.Equal([["Struttura", "CIN"], ["Casa Prova", "IT058091C2TEST0001"]], table.Rows!);
    }

    [Theory]
    [InlineData(FakePortalMood.Captcha, PortalBrowserErrors.Captcha)]
    [InlineData(FakePortalMood.Refusing, PortalBrowserErrors.Refused)]
    [InlineData(FakePortalMood.Down, PortalBrowserErrors.SiteDown)]
    public async Task Obstacle_IsSaidAndNotWorkedAround(FakePortalMood mood, string error)
    {
        _portal.Mood = mood;
        var session = await BrowserSessionAsync(BrowserService.Session());

        var reply = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/accesso", Expect = Inside, TimeoutMs = 6000 });

        Assert.Equal((false, error), (reply.Ok, reply.Error));
        Assert.Equal(mood == FakePortalMood.Captcha, reply.Captcha);
    }

    [Fact]
    public async Task State_OpensTheSiteAgainWithoutThePassword()
    {
        var first = await SignedInAsync();
        var state = (await ActAsync(first, new PortalBrowserAction(PortalBrowserActions.State) { Hosts = [FakePortal.Host] })).State;
        await CloseAsync(first);

        var again = await BrowserSessionAsync(BrowserService.Session(state: state));
        var page = await ActAsync(again, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/accesso", Expect = Inside });
        var fresh = await BrowserSessionAsync(BrowserService.Session());
        var stranger = await ActAsync(fresh, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/accesso", Expect = Inside, TimeoutMs = 1500 });

        Assert.Equal("in", page.Matched);
        // Two browsers at the same time know nothing of each other.
        Assert.False(stranger.Ok);
        Assert.Equal(1, _portal.PasswordsReceived);
    }

    [Fact]
    public async Task State_LeavesOutTheSitesNotAskedFor()
    {
        var session = await SignedInAsync();

        var state = (await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.State) { Hosts = [FakePortal.ProviderHost] })).State;

        Assert.DoesNotContain("sessione", state ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Person_SeesThePageAndUsesItWithMouseAndKeyboard()
    {
        var session = await BrowserHome();

        var picture = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Frame));
        // The first field is reached with the keyboard, as somebody would do in front of the page.
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Key) { Value = "Tab" });
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Type) { Value = FakePortal.User });
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Key) { Value = "Tab" });
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Type) { Value = FakePortal.Password });
        await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Key) { Value = "Enter" });
        var inside = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = Inside });

        Assert.Equal([0xFF, 0xD8, 0xFF], picture.Image!.Take(3));
        Assert.True(picture is { Width: > 0, Height: > 0 });
        Assert.Equal("in", inside.Matched);
    }

    [Fact]
    public async Task Places_AreLimitedAndComeBack()
    {
        var first = await BrowserSessionAsync(BrowserService.Session());
        await BrowserSessionAsync(BrowserService.Session());

        var third = await _client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);

        await CloseAsync(first);
        Assert.NotEmpty(await BrowserSessionAsync(BrowserService.Session()));
        Assert.Equal(PortalBrowserErrors.SessionGone, (await ActAsync(first, new PortalBrowserAction(PortalBrowserActions.Outline))).Error);
    }

    [Fact]
    public async Task Session_EndsByItselfAndLeavesNothing()
    {
        // Ten seconds is the least a session lasts.
        var session = await BrowserSessionAsync(BrowserService.Session(seconds: 10, idle: 10));
        Assert.NotEmpty(BrowserService.ProcessesIn(_service.Folder));

        await BrowserService.AssertNothingLeftAsync(_service.Folder);

        Assert.Equal(PortalBrowserErrors.SessionGone, (await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Outline))).Error);
    }

    private async Task<string> BrowserSessionAsync(PortalBrowserSession session) => await _service.OpenAsync(_client, session);

    private async Task<string> BrowserHome(PortalBrowserSession? wanted = null)
    {
        var session = await BrowserSessionAsync(wanted ?? BrowserService.Session());
        var page = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = $"http://{FakePortal.Host}/accesso" });
        Assert.True(page.Ok, page.Error);
        return session;
    }

    private async Task<string> SignedInAsync()
    {
        var session = await BrowserHome();
        await FillAsync(session, "Nome utente", FakePortal.User, PortalSecretKinds.User);
        await FillAsync(session, "Password", FakePortal.Password, PortalSecretKinds.Password);
        await ActAsync(session, Click("button", "Accedi"));
        Assert.Equal("in", (await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = Inside })).Matched);
        return session;
    }

    private async Task<PortalBrowserReply> FillAsync(string session, string label, string value, string? secret, bool ok = true)
    {
        var reply = await ActAsync(session, new PortalBrowserAction(PortalBrowserActions.Fill) { Target = [new PortalLocator(PortalLocatorKinds.Label, label)], Value = value, Secret = secret, TimeoutMs = 3000 });
        Assert.Equal(ok, reply.Ok);
        return reply;
    }

    private Task<PortalBrowserReply> ActAsync(string session, PortalBrowserAction action) => BrowserService.ActAsync(_client, session, action);

    private Task CloseAsync(string session) => _client.DeleteAsync($"{PortalBrowserProtocol.SessionsPath}/{session}");

    private static PortalBrowserAction Click(string role, string name) => new(PortalBrowserActions.Click) { Target = [new PortalLocator(PortalLocatorKinds.Role, role, name)] };

    private static PortalBrowserAction Download(string link, string type) =>
        new(PortalBrowserActions.Download) { Target = [new PortalLocator(PortalLocatorKinds.Role, "link", link)], FileTypes = [type], TimeoutMs = 5000 };
}
