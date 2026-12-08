using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Web.Extensions;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Resend;
using Xunit;

namespace Casazen.Tests.Unit.Email;

public class ResendEmailServiceTests
{
    [Fact]
    public async Task SendEmailAsync_SenderOnCasazenDomain_IsSentUnchanged()
    {
        EmailMessage? sent = null;
        var resend = new Mock<IResend>();
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .Callback<EmailMessage, CancellationToken>((message, _) => sent = message)
            .ReturnsAsync(new ResendResponse<Guid>(Guid.NewGuid(), null));
        var service = new ResendEmailService(
            resend.Object, EmailTestHelpers.ConfiguredEmail("noreply@casazen.app"), NullLogger<ResendEmailService>.Instance);

        var result = await service.SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>");

        Assert.True(result.Success);
        Assert.NotNull(sent);
        Assert.Equal("noreply@casazen.app", sent.From.Email);
        Assert.Equal("CasaZen", sent.From.DisplayName);
        Assert.DoesNotContain("resend.dev", sent.From.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildMessage_FromName_IsSanitizedAndAddressUnchanged()
    {
        var settings = new EmailOptions { ApiKey = "re_test_key", FromAddress = "noreply@casazen.app", FromName = "CasaZen" };
        var hostile = "  \"Casa <Aurora>\"\r\nBcc: evil@x.test [VIP] " + new string('A', 100);

        var message = ResendEmailService.BuildMessage(settings, "guest@example.com", "Oggetto", "<p>Ciao</p>", "host@aurora.test", headers: null, fromName: hostile);

        Assert.Equal("noreply@casazen.app", message.From.Email);
        var name = message.From.DisplayName!;
        Assert.StartsWith("Casa Aurora Bcc evilx.test VIP ", name, StringComparison.Ordinal);
        Assert.Equal(64, name.Length);
        Assert.All(name, c => Assert.False(char.IsControl(c), "a control character in the display name"));
        Assert.DoesNotContain("\"", name, StringComparison.Ordinal);
        Assert.DoesNotContain("<", name, StringComparison.Ordinal);
        Assert.DoesNotContain(">", name, StringComparison.Ordinal);
        Assert.DoesNotContain("[", name, StringComparison.Ordinal);
        Assert.DoesNotContain("@", name, StringComparison.Ordinal);

        var nothing = ResendEmailService.BuildMessage(settings, "guest@example.com", "Oggetto", "<p>Ciao</p>", fromName: "<>[]\r\n");
        var none = ResendEmailService.BuildMessage(settings, "guest@example.com", "Oggetto", "<p>Ciao</p>");
        Assert.Equal("CasaZen", nothing.From.DisplayName);
        Assert.Equal("CasaZen", none.From.DisplayName);
        Assert.Equal("noreply@casazen.app", nothing.From.Email);
        Assert.Equal("noreply@casazen.app", none.From.Email);
    }

    [Fact]
    public async Task SendEmailAsync_InTheHostsName_HandsTheProviderTheHostNameOnTheConfiguredAddress()
    {
        EmailMessage? sent = null;
        var resend = new Mock<IResend>();
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .Callback<EmailMessage, CancellationToken>((message, _) => sent = message)
            .ReturnsAsync(new ResendResponse<Guid>(Guid.NewGuid(), null));
        var service = new ResendEmailService(
            resend.Object, EmailTestHelpers.ConfiguredEmail("noreply@casazen.app"), NullLogger<ResendEmailService>.Instance);

        var result = await service.SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>", "host@aurora.test", "Casa Aurora");

        Assert.True(result.Success);
        Assert.NotNull(sent);
        Assert.Equal("noreply@casazen.app", sent.From.Email);
        Assert.Equal("Casa Aurora", sent.From.DisplayName);
    }

    [Fact]
    public async Task SendEmailAsync_ThroughHttpApi_PostsConfiguredSenderAndApiKey()
    {
        var handler = new CapturingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Mock.Of<IBackgroundJobClient>());
        services.AddCasazenEmail(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:ApiKey"] = "re_test_key",
                ["Email:FromAddress"] = "noreply@casazen.app",
                ["Email:FromName"] = "CasaZen",
                ["App:PublicSiteBaseUrl"] = "https://app.example.org",
            }).Build(),
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production));
        services.ConfigureHttpClientDefaults(builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IEmailService>()
            .SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>");

        Assert.True(result.Success, result.ErrorDetail);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https", request.Uri.Scheme);
        Assert.EndsWith("/emails", request.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer re_test_key", request.Authorization);
        using var body = JsonDocument.Parse(request.Body);
        var from = body.RootElement.GetProperty("from").GetString();
        Assert.Contains("noreply@casazen.app", from);
        Assert.DoesNotContain("resend.dev", request.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendEmailWithHeadersAsync_ThroughHttpApi_PostsTheListUnsubscribeHeaders()
    {
        var handler = new CapturingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Mock.Of<IBackgroundJobClient>());
        services.AddCasazenEmail(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:ApiKey"] = "re_test_key",
                ["Email:FromAddress"] = "noreply@casazen.app",
                ["App:PublicSiteBaseUrl"] = "https://app.example.org",
            }).Build(),
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production));
        services.ConfigureHttpClientDefaults(builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        const string oneClick = "<https://api.example.org/api/public/marketing/unsubscribe?orgId=1&emailHash=2&expiresAt=3&signature=4>";

        var result = await scope.ServiceProvider.GetRequiredService<IEmailService>().SendEmailWithHeadersAsync(
            "guest@example.com",
            "Offerta",
            "<p>Ciao</p>",
            new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = oneClick,
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            });

        Assert.True(result.Success, result.ErrorDetail);
        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var headers = body.RootElement.GetProperty("headers");
        Assert.Equal(oneClick, headers.GetProperty("List-Unsubscribe").GetString());
        Assert.Equal("List-Unsubscribe=One-Click", headers.GetProperty("List-Unsubscribe-Post").GetString());
    }

    [Fact]
    public async Task SendCampaignEmailAsync_WithAMarketingAccount_UsesItsKeyAndAddress_WhileOtherMailStaysOnTheTransactionalOne()
    {
        var handler = new CapturingHandler();
        await using var provider = EmailProvider(handler, new Dictionary<string, string?>
        {
            ["Email:MarketingApiKey"] = "re_marketing_key",
            ["Email:MarketingFromAddress"] = "news@mail.casazen.app",
        });
        await using var scope = provider.CreateAsyncScope();
        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var deliveryId = Guid.NewGuid();

        var campaign = await email.SendCampaignEmailAsync(
            "guest@example.com", "Offerta", "<p>Ciao</p>", new Dictionary<string, string>(), "Casa Rossi", deliveryId, "titolare@rossi-host.it");
        var stay = await email.SendEmailAsync("guest@example.com", "Check-in", "<p>Ciao</p>");

        Assert.True(campaign.Success, campaign.ErrorDetail);
        Assert.True(stay.Success, stay.ErrorDetail);
        Assert.Equal(2, handler.Requests.Count);
        var (campaignRequest, stayRequest) = (handler.Requests[0], handler.Requests[1]);
        Assert.Equal("Bearer re_marketing_key", campaignRequest.Authorization);
        using var campaignBody = JsonDocument.Parse(campaignRequest.Body);
        Assert.Contains("news@mail.casazen.app", campaignBody.RootElement.GetProperty("from").GetString());
        Assert.Contains("Casa Rossi", campaignBody.RootElement.GetProperty("from").GetString());
        Assert.Contains(deliveryId.ToString("N"), campaignRequest.Body);
        Assert.Equal("titolare@rossi-host.it", campaignBody.RootElement.GetProperty("reply_to").EnumerateArray().Single().GetString());
        Assert.Equal("Bearer re_test_key", stayRequest.Authorization);
        using var stayBody = JsonDocument.Parse(stayRequest.Body);
        Assert.Contains("noreply@casazen.app", stayBody.RootElement.GetProperty("from").GetString());
    }

    [Fact]
    public async Task SendEmailWithHeadersAsync_ARoutinePromotion_UsesTheMarketingAccountEvenWithoutADelivery()
    {
        var handler = new CapturingHandler();
        await using var provider = EmailProvider(handler, new Dictionary<string, string?>
        {
            ["Email:MarketingApiKey"] = "re_marketing_key",
            ["Email:MarketingFromAddress"] = "news@your-stay.example",
        });
        await using var scope = provider.CreateAsyncScope();
        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();

        var promo = await email.SendEmailWithHeadersAsync(
            "guest@example.com", "Offerta", "<p>Ciao</p>",
            new Dictionary<string, string> { ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click" },
            "host@casa.example", "Villa Rosa", "guest-message/0123abcd");
        var stay = await email.SendEmailAsync("guest@example.com", "Check-in", "<p>Ciao</p>");

        Assert.True(promo.Success, promo.ErrorDetail);
        Assert.True(stay.Success, stay.ErrorDetail);
        var (promoRequest, stayRequest) = (handler.Requests[0], handler.Requests[1]);
        Assert.Equal("Bearer re_marketing_key", promoRequest.Authorization);
        Assert.Equal("guest-message/0123abcd", promoRequest.IdempotencyKey);
        using var promoBody = JsonDocument.Parse(promoRequest.Body);
        Assert.Contains("news@your-stay.example", promoBody.RootElement.GetProperty("from").GetString());
        Assert.DoesNotContain("campaign_delivery", promoRequest.Body, StringComparison.Ordinal);
        Assert.Equal("Bearer re_test_key", stayRequest.Authorization);
        using var stayBody = JsonDocument.Parse(stayRequest.Body);
        Assert.Contains("noreply@casazen.app", stayBody.RootElement.GetProperty("from").GetString());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("re_marketing_key", null)]
    [InlineData(null, "news@mail.casazen.app")]
    [InlineData("marketing_key_without_prefix", "news@mail.casazen.app")]
    [InlineData("re_YOUR_RESEND_MARKETING_ACCOUNT_API_KEY", "news@YOUR_MARKETING_SENDING_SUBDOMAIN")]
    [InlineData("re_YOUR_RESEND_MARKETING_ACCOUNT_API_KEY", "news@mail.casazen.app")]
    [InlineData("re_marketing_key", "news@YOUR_MARKETING_SENDING_SUBDOMAIN")]
    public async Task SendCampaignEmailAsync_WithoutACompleteMarketingAccount_FallsBackToTheTransactionalOne(string? key, string? address)
    {
        var handler = new CapturingHandler();
        await using var provider = EmailProvider(handler, new Dictionary<string, string?>
        {
            ["Email:MarketingApiKey"] = key,
            ["Email:MarketingFromAddress"] = address,
        });
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IEmailService>().SendCampaignEmailAsync(
            "guest@example.com", "Offerta", "<p>Ciao</p>", new Dictionary<string, string>(), "Casa Rossi", Guid.NewGuid(), null);

        Assert.True(result.Success, result.ErrorDetail);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer re_test_key", request.Authorization);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Contains("noreply@casazen.app", body.RootElement.GetProperty("from").GetString());
    }

    private static ServiceProvider EmailProvider(CapturingHandler handler, Dictionary<string, string?> extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Email:ApiKey"] = "re_test_key",
            ["Email:FromAddress"] = "noreply@casazen.app",
            ["Email:FromName"] = "CasaZen",
            ["App:PublicSiteBaseUrl"] = "https://app.example.org",
        };
        foreach (var (name, value) in extra)
            settings[name] = value;
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Mock.Of<IBackgroundJobClient>());
        services.AddCasazenEmail(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production));
        services.ConfigureHttpClientDefaults(builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task SendEmailAsync_NotConfigured_SkipsWithoutCallingProvider()
    {
        var resend = new Mock<IResend>(MockBehavior.Strict);
        var options = Microsoft.Extensions.Options.Options.Create(new EmailOptions { ApiKey = "", FromAddress = "" });
        var service = new ResendEmailService(resend.Object, options, NullLogger<ResendEmailService>.Instance);

        var result = await service.SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>");

        Assert.False(result.Success);
        Assert.True(result.Skipped);
        Assert.Equal(EmailSendResult.NotConfiguredDetail, result.ErrorDetail);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, ErrorType.RateLimitExceeded)]
    [InlineData(HttpStatusCode.InternalServerError, ErrorType.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden, ErrorType.InvalidFromAddress)]
    public async Task SendEmailAsync_ProviderError_ReturnsFailureWithTransientFlagFromProvider(
        HttpStatusCode status,
        ErrorType errorType)
    {
        var exception = new ResendException(status, errorType, "provider error", null);
        var resend = new Mock<IResend>();
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResendResponse<Guid>(exception, null));
        var service = new ResendEmailService(
            resend.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<ResendEmailService>.Instance);

        var result = await service.SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>");

        Assert.False(result.Success);
        Assert.False(result.Skipped);
        Assert.Equal(exception.IsTransient, result.IsTransient);
    }

    [Fact]
    public async Task SendCampaignEmailAsync_TheSameDeliveryWithAnotherBody_IsAPermanentFailure_NotARetry()
    {
        var exception = new ResendException(HttpStatusCode.Conflict, ErrorType.InvalidIdempotentRequest, "same key, other payload", null);
        var resend = new Mock<IResend>();
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResendResponse<Guid>(exception, null));
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<string>(), It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResendResponse<Guid>(exception, null));
        var service = new ResendEmailService(
            resend.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<ResendEmailService>.Instance);

        var result = await service.SendCampaignEmailAsync("guest@casa.example", "Offerta", "<p>Ciao</p>",
            new Dictionary<string, string>(), "Villa Rosa", Guid.NewGuid(), "host@casa.example");

        Assert.False(result.Success);
        Assert.False(result.IsTransient);
    }

    [Fact]
    public async Task SendEmailWithHeadersAsync_InTheHostsName_PostsTheReplyAddressTheSenderNameAndTheHeaders()
    {
        var handler = new CapturingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Mock.Of<IBackgroundJobClient>());
        services.AddCasazenEmail(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:ApiKey"] = "re_test_key",
                ["Email:FromAddress"] = "noreply@casazen.app",
                ["App:PublicSiteBaseUrl"] = "https://app.example.org",
            }).Build(),
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production));
        services.ConfigureHttpClientDefaults(builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IEmailService>().SendEmailWithHeadersAsync(
            "guest@casa.example", "Offerta", "<p>Ciao</p>",
            new Dictionary<string, string> { ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click" },
            "host@casa.example", "Villa Rosa", "guest-message/0123abcd");

        Assert.True(result.Success, result.ErrorDetail);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("guest-message/0123abcd", request.IdempotencyKey);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("host@casa.example", body.RootElement.GetProperty("reply_to").EnumerateArray().Single().GetString());
        Assert.StartsWith("Villa Rosa", body.RootElement.GetProperty("from").GetString());
        Assert.Contains("noreply@casazen.app", body.RootElement.GetProperty("from").GetString());
        Assert.Equal("List-Unsubscribe=One-Click", body.RootElement.GetProperty("headers").GetProperty("List-Unsubscribe-Post").GetString());
    }

    [Fact]
    public async Task SendEmailAsync_NetworkFailure_ReturnsTransientFailure()
    {
        var resend = new Mock<IResend>();
        resend
            .Setup(r => r.EmailSendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection reset"));
        var service = new ResendEmailService(
            resend.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<ResendEmailService>.Instance);

        var result = await service.SendEmailAsync("guest@example.com", "Oggetto", "<p>Ciao</p>");

        Assert.False(result.Success);
        Assert.True(result.IsTransient);
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Authorization, string Body, string? IdempotencyKey = null);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body,
                request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"id\":\"{Guid.NewGuid()}\"}}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
