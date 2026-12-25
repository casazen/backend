using System.Net;
using System.Net.Sockets;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

/// <summary>No test touches the network: the DNS is made up, and an address that is refused is never connected.</summary>
public class AgentWebhookSenderTests
{
    private const string Url = "https://lavanderia.example.com/casazen";

    private static readonly DateTimeOffset Now = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    private readonly string _secret = WebhookSignature.NewSecret();

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.8.8.8")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("100.64.12.1")]
    [InlineData("169.254.10.10")]
    [InlineData("169.254.169.254")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd12:3456::7")]
    [InlineData("fd00:ec2::254")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:192.168.1.10")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:1::")]
    public async Task SendAsync_NameThatLeadsInside_IsBlocked(string address)
    {
        var dns = new Dns { ["lavanderia.example.com"] = [IPAddress.Parse(address)] };
        using var sender = Networked(dns);

        var answer = await sender.SendAsync(Message(Url), CancellationToken.None);

        Assert.Equal(new AgentWebhookAnswer(AgentWebhookOutcome.Blocked), answer);
        Assert.Equal(["lavanderia.example.com"], dns.Lookups);
    }

    [Fact]
    public async Task SendAsync_OnePrivateAddressAmongPublicOnes_IsBlocked()
    {
        using var sender = Networked(new Dns { ["lavanderia.example.com"] = [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.0.0.5")] });

        Assert.Equal(AgentWebhookOutcome.Blocked, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
    }

    // The name is looked up once, by the connection itself: an answer that turns private right after the check has no second look-up to come in by.
    [Fact]
    public async Task SendAsync_NameThatChangesBetweenTwoLookUps_IsLookedUpOnceForEachConnection()
    {
        var dns = new Dns { ["lavanderia.example.com"] = [IPAddress.Parse("10.0.0.5")] };
        dns.Then("lavanderia.example.com", IPAddress.Parse("93.184.215.14"));
        using var sender = Networked(dns);

        Assert.Equal(AgentWebhookOutcome.Blocked, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
        Assert.Single(dns.Lookups);
    }

    [Theory]
    [InlineData("http://lavanderia.example.com/casazen")]
    [InlineData("https://127.0.0.1/casazen")]
    [InlineData("https://[::1]/casazen")]
    [InlineData("https://[::ffff:10.0.0.5]/casazen")]
    [InlineData("https://2130706433/casazen")]
    [InlineData("https://0x7f.1/casazen")]
    [InlineData("https://localhost/casazen")]
    [InlineData("https://user:pass@lavanderia.example.com/casazen")]
    [InlineData("https://lavanderia.example.com:22/casazen")]
    [InlineData("ftp://lavanderia.example.com/casazen")]
    [InlineData("casazen")]
    public async Task SendAsync_AddressThatIsNotAPublicHttpsName_IsBlockedBeforeTheDns(string url)
    {
        var dns = new Dns();
        using var sender = Networked(dns);

        Assert.Equal(AgentWebhookOutcome.Blocked, (await sender.SendAsync(Message(url), CancellationToken.None)).Outcome);
        Assert.Empty(dns.Lookups);
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "https://169.254.169.254/latest/meta-data/")]
    [InlineData(HttpStatusCode.PermanentRedirect, "https://127.0.0.1/admin")]
    [InlineData(HttpStatusCode.PermanentRedirect, "https://localhost/admin")]
    [InlineData(HttpStatusCode.PermanentRedirect, "https://[::ffff:10.0.0.5]/admin")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "http://lavanderia.example.com/casazen")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "https://altro.example.com/casazen")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "//altro.example.com/casazen")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "https://lavanderia.example.com:8443/casazen")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "file:///etc/passwd")]
    [InlineData(HttpStatusCode.TemporaryRedirect, null)]
    [InlineData(HttpStatusCode.Found, "https://lavanderia.example.com/nuovo")]
    [InlineData(HttpStatusCode.MovedPermanently, "https://lavanderia.example.com/nuovo")]
    [InlineData(HttpStatusCode.SeeOther, "https://lavanderia.example.com/nuovo")]
    public async Task SendAsync_SentToAnotherPlace_DoesNotFollow(HttpStatusCode status, string? location)
    {
        var http = new Stub(_ => Redirect(status, location));
        using var sender = Stubbed(http);

        var answer = await sender.SendAsync(Message(Url), CancellationToken.None);

        Assert.Equal(new AgentWebhookAnswer(AgentWebhookOutcome.Redirected, (int)status), answer);
        Assert.Single(http.Requests);
    }

    // A redirect inside the confirmed host opens a new connection: its address is checked again.
    [Fact]
    public async Task SendAsync_RedirectOnTheSameHostThatNowLeadsInside_IsBlocked()
    {
        var dns = new Dns { ["lavanderia.example.com"] = [IPAddress.Parse("10.0.0.7")] };
        var options = new SafeExternalHttpOptions();
        using var sender = new AgentWebhookSender(
            options, new FirstAnswer(Redirect(HttpStatusCode.TemporaryRedirect, "/nuovo"), SafeExternalHttpClient.CreateHandler(options, dns)), new FakeTimeProvider(Now),
            NullLogger<AgentWebhookSender>.Instance);

        Assert.Equal(AgentWebhookOutcome.Blocked, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
        Assert.Equal(["lavanderia.example.com"], dns.Lookups);
    }

    [Fact]
    public async Task SendAsync_RedirectInsideTheHost_SendsTheSameMessageThere()
    {
        var http = new Stub(request => request.Path == "/casazen" ? Redirect(HttpStatusCode.PermanentRedirect, "/nuovo") : new HttpResponseMessage(HttpStatusCode.OK));
        using var sender = Stubbed(http);

        Assert.Equal(new AgentWebhookAnswer(AgentWebhookOutcome.Delivered, 200), await sender.SendAsync(Message(Url), CancellationToken.None));
        Assert.Equal(["/casazen", "/nuovo"], http.Requests.Select(request => request.Path));
        Assert.Equal(http.Requests[0] with { Path = "/nuovo" }, http.Requests[1]);
    }

    [Fact]
    public async Task SendAsync_RedirectThatNeverEnds_Stops()
    {
        var http = new Stub(_ => Redirect(HttpStatusCode.TemporaryRedirect, "/ancora"));
        using var sender = Stubbed(http, new SafeExternalHttpOptions { MaxRedirects = 2 });

        Assert.Equal(AgentWebhookOutcome.Redirected, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task SendAsync_Message_IsSignedOnTheBytesThatLeave()
    {
        var http = new Stub(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var sender = Stubbed(http);

        await sender.SendAsync(Message(Url, "{\"città\":\"Forlì\"}"), CancellationToken.None);

        var sent = Assert.Single(http.Requests);
        Assert.Equal(("POST", "msg_1", $"{Now.ToUnixTimeSeconds()}", "{\"città\":\"Forlì\"}"), (sent.Method, sent.Id, sent.Timestamp, sent.Body));
        Assert.True(WebhookSignature.IsValid(_secret, Encoding.UTF8.GetBytes(sent.Body), sent.Id, sent.Timestamp, sent.Signature, Now.ToUnixTimeSeconds()));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, AgentWebhookOutcome.Delivered)]
    [InlineData(HttpStatusCode.NoContent, AgentWebhookOutcome.Delivered)]
    [InlineData(HttpStatusCode.BadRequest, AgentWebhookOutcome.Refused)]
    [InlineData(HttpStatusCode.Unauthorized, AgentWebhookOutcome.Refused)]
    [InlineData(HttpStatusCode.Gone, AgentWebhookOutcome.Refused)]
    [InlineData(HttpStatusCode.RequestTimeout, AgentWebhookOutcome.Unreachable)]
    [InlineData(HttpStatusCode.TooManyRequests, AgentWebhookOutcome.Unreachable)]
    [InlineData(HttpStatusCode.InternalServerError, AgentWebhookOutcome.Unreachable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AgentWebhookOutcome.Unreachable)]
    public async Task SendAsync_Answer_SaysWhetherToTryAgain(HttpStatusCode status, AgentWebhookOutcome expected)
    {
        using var sender = Stubbed(new Stub(_ => new HttpResponseMessage(status)));

        Assert.Equal(new AgentWebhookAnswer(expected, (int)status), await sender.SendAsync(Message(Url), CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_NameThatDoesNotExist_IsUnreachable()
    {
        using var sender = Networked(new Dns());

        Assert.Equal(AgentWebhookOutcome.Unreachable, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task SendAsync_NoAnswerInTime_IsUnreachable()
    {
        using var sender = Stubbed(new Stub(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), new SafeExternalHttpOptions { TimeoutSeconds = 1 });

        Assert.Equal(AgentWebhookOutcome.Unreachable, (await sender.SendAsync(Message(Url), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task SendAsync_WorkStopped_DoesNotSayUnreachable()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        using var sender = Stubbed(new Stub(ct => Task.FromCanceled<HttpResponseMessage>(ct)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(Message(Url), stopped.Token));
    }

    private AgentWebhookMessage Message(string url, string body = "{}") => new(url, _secret, "msg_1", Encoding.UTF8.GetBytes(body));

    private static AgentWebhookSender Networked(IExternalHostResolver dns) =>
        new(Options.Create(new SafeExternalHttpOptions()), dns, new FakeTimeProvider(Now), NullLogger<AgentWebhookSender>.Instance);

    private static AgentWebhookSender Stubbed(HttpMessageHandler http, SafeExternalHttpOptions? options = null) =>
        new(options ?? new SafeExternalHttpOptions(), http, new FakeTimeProvider(Now), NullLogger<AgentWebhookSender>.Instance);

    private static HttpResponseMessage Redirect(HttpStatusCode status, string? location)
    {
        var response = new HttpResponseMessage(status);
        if (location is not null)
            response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    private sealed class Dns : IExternalHostResolver
    {
        private readonly Dictionary<string, Queue<IPAddress[]>> _records = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Lookups { get; } = [];

        public IPAddress[] this[string host]
        {
            set => _records[host] = new Queue<IPAddress[]>([value]);
        }

        public void Then(string host, params IPAddress[] addresses) => _records[host].Enqueue(addresses);

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Lookups.Add(host);
            return _records.TryGetValue(host, out var answers) && answers.TryDequeue(out var addresses)
                ? Task.FromResult(addresses)
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
        }
    }

    private sealed record Sent(string Method, string Path, string Id, string Timestamp, string Signature, string Body);

    private sealed class Stub(Func<Sent, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public Stub(Func<Sent, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public Stub(Func<CancellationToken, Task<HttpResponseMessage>> respond)
            : this((_, ct) => respond(ct))
        {
        }

        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(' ', values) : string.Empty;

            var sent = new Sent(
                request.Method.Method, request.RequestUri!.AbsolutePath, Header(WebhookSignature.IdHeader), Header(WebhookSignature.TimestampHeader), Header(WebhookSignature.SignatureHeader),
                Encoding.UTF8.GetString(await request.Content!.ReadAsByteArrayAsync(CancellationToken.None)));
            Requests.Add(sent);
            return await respond(sent, cancellationToken);
        }
    }

    private sealed class FirstAnswer(HttpResponseMessage first, HttpMessageHandler network) : DelegatingHandler(network)
    {
        private int _sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _sent) == 1 ? Task.FromResult(first) : base.SendAsync(request, cancellationToken);
    }
}
