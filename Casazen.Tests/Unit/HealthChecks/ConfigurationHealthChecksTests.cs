using Casazen.Core.Features;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Storage;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Configuration;
using Casazen.Web.Controllers;
using Casazen.Web.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.HealthChecks;

public class ConfigurationHealthChecksTests
{
    private const string SecretValue = "sk_live_51SecretValueNeverShown";
    private const string WebhookValue = "whsec_PlatformSecretNeverShown";
    private const string ConnectWebhookValue = "whsec_ConnectSecretNeverShown";

    private static readonly Dictionary<string, string?> CompleteStripe = new()
    {
        ["Stripe:SecretKey"] = SecretValue,
        ["Stripe:PublishableKey"] = "pk_live_51PublishableValue",
        ["Stripe:WebhookSecret"] = WebhookValue,
        ["Stripe:ConnectWebhookSecret"] = ConnectWebhookValue,
        ["Billing:Prices:Starter"] = "price_1Starter",
        ["Billing:Prices:Pro"] = "price_1Pro",
        ["Billing:Prices:Scale"] = "price_1Scale",
    };

    [Fact]
    public async Task StripeCheck_AllKeysConfigured_ReturnsHealthy()
    {
        var result = await CheckStripeAsync(CompleteStripe);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("live mode", result.Description);
    }

    [Fact]
    public async Task StripeCheck_Base31Only_ReportsMissingBasePricesWithoutRequiringRetiredPlans()
    {
        var configuration = new Dictionary<string, string?>(CompleteStripe)
        {
            ["Features:Base31Checkout"] = "true",
            ["Billing:Prices:Starter"] = "",
            ["Billing:Prices:Pro"] = "",
            ["Billing:Prices:Scale"] = "",
            ["Billing:Base31:Prices:host"] = "price_host",
            ["Billing:Base31:Prices:agency"] = "price_agency",
        };
        var missing = await CheckStripeAsync(configuration);
        Assert.Equal(HealthStatus.Degraded, missing.Status);
        Assert.Contains("Billing__Base31__Prices__extra-home", missing.Description);
        Assert.DoesNotContain("Billing__Prices__Pro", missing.Description);
        Assert.DoesNotContain(SecretValue, missing.Description);

        configuration["Billing:Base31:Prices:extra-home"] = "price_extra";
        Assert.Equal(HealthStatus.Healthy, (await CheckStripeAsync(configuration)).Status);
    }

    [Fact]
    public async Task StripeCheck_ConnectWebhookSecretAndPublishableKeyMissing_ReturnsDegradedNamingOnlyVariables()
    {
        var configuration = new Dictionary<string, string?>(CompleteStripe)
        {
            ["Stripe:ConnectWebhookSecret"] = null,
            ["Stripe:PublishableKey"] = null,
        };

        var result = await CheckStripeAsync(configuration);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Stripe__ConnectWebhookSecret", result.Description);
        Assert.Contains("Stripe__PublishableKey", result.Description);
        Assert.DoesNotContain("Stripe__SecretKey", result.Description);
        Assert.DoesNotContain(SecretValue, result.Description);
        Assert.DoesNotContain(WebhookValue, result.Description);
    }

    [Fact]
    public async Task StripeCheck_AppsettingsPlaceholders_ReturnsDegraded()
    {
        var result = await CheckStripeAsync(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "sk_test_YOUR_KEY",
            ["Stripe:PublishableKey"] = "pk_test_YOUR_KEY",
            ["Stripe:WebhookSecret"] = "whsec_YOUR_SECRET",
            ["Stripe:ConnectWebhookSecret"] = "whsec_YOUR_CONNECT_SECRET",
        });

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Stripe__SecretKey, Stripe__PublishableKey, Stripe__WebhookSecret, Stripe__ConnectWebhookSecret", result.Description);
    }

    [Fact]
    public async Task StripeCheck_LiveSecretWithTestPublishableKey_ReturnsDegraded()
    {
        var configuration = new Dictionary<string, string?>(CompleteStripe) { ["Stripe:PublishableKey"] = "pk_test_51Other" };

        var result = await CheckStripeAsync(configuration);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("different modes", result.Description);
    }

    [Fact]
    public async Task StripeCheck_PlanWithoutPriceId_ReturnsDegradedNamingThePlanVariable()
    {
        var configuration = new Dictionary<string, string?>(CompleteStripe) { ["Billing:Prices:Scale"] = "price_PLACEHOLDER_scale" };

        var result = await CheckStripeAsync(configuration);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Billing__Prices__Scale", result.Description);
        Assert.DoesNotContain("Billing__Prices__Pro", result.Description);
        Assert.DoesNotContain("price_PLACEHOLDER_scale", result.Description);
    }

    [Fact]
    public async Task StripeCheck_WebhookSecretWithWrongPrefix_ReturnsDegraded()
    {
        var configuration = new Dictionary<string, string?>(CompleteStripe) { ["Stripe:ConnectWebhookSecret"] = "sk_live_wrong_value" };

        var result = await CheckStripeAsync(configuration);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Stripe__ConnectWebhookSecret is not a webhook signing secret", result.Description);
        Assert.DoesNotContain("sk_live_wrong_value", result.Description);
    }

    [Fact]
    public async Task Auth0Check_JwtSettingsAndManagementClient_ReturnsHealthy()
    {
        var result = await CheckAuth0Async(new Auth0Options
        {
            Domain = "casazen.eu.auth0.com",
            Audience = "https://casazen-api",
            ManagementClientId = "m2m-client",
            ManagementClientSecret = "m2m-secret",
        });

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Auth0Check_WithoutManagementClient_ReturnsDegraded()
    {
        var result = await CheckAuth0Async(new Auth0Options { Domain = "casazen.eu.auth0.com", Audience = "https://casazen-api" });

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Auth0__ManagementClientId", result.Description);
    }

    [Fact]
    public async Task Auth0Check_LegacyStaticToken_ReturnsDegraded()
    {
        var result = await CheckAuth0Async(new Auth0Options
        {
            Domain = "casazen.eu.auth0.com",
            Audience = "https://casazen-api",
            ManagementApiToken = "eyJ.legacy.token",
        });

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("deprecated", result.Description);
        Assert.DoesNotContain("eyJ.legacy.token", result.Description);
    }

    [Fact]
    public async Task Auth0Check_PlaceholderDomainInProduction_ReturnsUnhealthy()
    {
        var result = await CheckAuth0Async(
            new Auth0Options { Domain = "your-domain.auth0.com", Audience = "https://casazen-api" },
            Environments.Production);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("Auth0__Domain", result.Description);
    }

    [Fact]
    public async Task Auth0Check_PlaceholderDomainInDevelopment_ReturnsDegraded()
    {
        var result = await CheckAuth0Async(
            new Auth0Options { Domain = "your-domain.auth0.com", Audience = "https://casazen-api" },
            Environments.Development);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task EmailCheck_ProviderNotConfigured_ReturnsDegraded()
    {
        var result = await CheckEmailAsync(new EmailOptions(), "https://app.example.org");

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Email__ApiKey", result.Description);
    }

    [Fact]
    public async Task EmailCheck_PublicSiteBaseUrlMissing_ReturnsDegraded()
    {
        var result = await CheckEmailAsync(ConfiguredEmail(), publicSiteBaseUrl: null);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("App__PublicSiteBaseUrl", result.Description);
    }

    [Fact]
    public async Task EmailCheck_Configured_ReturnsHealthy()
    {
        var result = await CheckEmailAsync(ConfiguredEmail(), "https://app.example.org");

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task EmailCheck_CrmMarketingOff_IgnoresTheMarketingSettings()
    {
        var result = await CheckEmailAsync(ConfiguredEmail(), "https://app.example.org");

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("whsec-hyphen-instead-of-underscore")]
    [InlineData("not-a-resend-secret")]
    [InlineData("whsec_YOUR_RESEND_MARKETING_WEBHOOK_SECRET")]
    public async Task EmailCheck_CrmMarketingOn_WithoutAResendSigningSecret_IsDegraded_AndNamesOnlyTheVariable(string? secret)
    {
        var result = await CheckEmailAsync(ConfiguredEmailWithMarketingAccount(), "https://app.example.org", crmMarketing: true, secret);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Email__MarketingWebhookSecret", result.Description);
        Assert.DoesNotContain("Emails are not sent", result.Description);
        if (secret is not null)
            Assert.DoesNotContain(secret, result.Description);
    }

    [Fact]
    public async Task EmailCheck_CrmMarketingOn_WithoutASeparateMarketingAccount_IsDegraded()
    {
        var result = await CheckEmailAsync(ConfiguredEmail(), "https://app.example.org", crmMarketing: true, "whsec_plJ3nmyCDGBKInavdOK15jsl");

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Email__MarketingApiKey", result.Description);
        Assert.Contains("Email__MarketingFromAddress", result.Description);
        Assert.DoesNotContain("Email__MarketingWebhookSecret", result.Description);
        Assert.DoesNotContain("plJ3nmyCDGBKInavdOK15jsl", result.Description);
    }

    [Fact]
    public async Task EmailCheck_CrmMarketingOn_MarketingAccountStillTheExamplePlaceholders_IsDegraded()
    {
        var email = ConfiguredEmail();
        email.MarketingApiKey = "re_YOUR_RESEND_MARKETING_ACCOUNT_API_KEY";
        email.MarketingFromAddress = "news@YOUR_MARKETING_SENDING_SUBDOMAIN";

        var result = await CheckEmailAsync(email, "https://app.example.org", crmMarketing: true, "whsec_plJ3nmyCDGBKInavdOK15jsl");

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("Email__MarketingApiKey", result.Description);
        Assert.DoesNotContain("YOUR_", result.Description);
    }

    [Fact]
    public async Task EmailCheck_CrmMarketingOn_BareBase64WebhookSecret_IsAcceptedLikeTheWebhook()
    {
        var result = await CheckEmailAsync(
            ConfiguredEmailWithMarketingAccount(), "https://app.example.org", crmMarketing: true, "plJ3nmyCDGBKInavdOK15jsl");

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task EmailCheck_CrmMarketingOn_FullyConfigured_ReturnsHealthy()
    {
        var result = await CheckEmailAsync(
            ConfiguredEmailWithMarketingAccount(), "https://app.example.org", crmMarketing: true, "whsec_plJ3nmyCDGBKInavdOK15jsl");

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task StorageCheck_S3_ReturnsHealthy()
    {
        var check = new StorageConfigurationHealthCheck(Options.Create(new StorageOptions { Provider = StorageOptions.S3Provider }));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task StorageCheck_LocalFileSystem_ReturnsDegraded()
    {
        var check = new StorageConfigurationHealthCheck(
            Options.Create(new StorageOptions { Provider = StorageOptions.FileSystemProvider }));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    private static Task<HealthCheckResult> CheckStripeAsync(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new StripeConfigurationHealthCheck(configuration).CheckHealthAsync(new HealthCheckContext());
    }

    private static Task<HealthCheckResult> CheckAuth0Async(Auth0Options options, string environment = "Production")
    {
        var hostEnvironment = new Mock<IHostEnvironment>();
        hostEnvironment.SetupGet(e => e.EnvironmentName).Returns(environment);
        return new Auth0ConfigurationHealthCheck(Options.Create(options), hostEnvironment.Object)
            .CheckHealthAsync(new HealthCheckContext());
    }

    private static Task<HealthCheckResult> CheckEmailAsync(
        EmailOptions email,
        string? publicSiteBaseUrl,
        bool crmMarketing = false,
        string? marketingWebhookSecret = null)
    {
        var links = new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = publicSiteBaseUrl }));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MarketingDeliveryWebhookController.SecretKey] = marketingWebhookSecret })
            .Build();
        var flags = crmMarketing ? new TestFeatureFlags(FeatureFlags.CrmMarketing) : new TestFeatureFlags();
        return new EmailConfigurationHealthCheck(Options.Create(email), links, configuration, flags).CheckHealthAsync(new HealthCheckContext());
    }

    private static EmailOptions ConfiguredEmailWithMarketingAccount()
    {
        var email = ConfiguredEmail();
        email.MarketingApiKey = "re_marketing_key";
        email.MarketingFromAddress = "news@mail.casazen.app";
        return email;
    }

    private static EmailOptions ConfiguredEmail() => new()
    {
        Provider = EmailOptions.ResendProvider,
        ApiKey = "re_live_key",
        FromAddress = "noreply@casazen.app",
    };
}
