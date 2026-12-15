using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Payments;
using Casazen.Infrastructure.Services;
using Casazen.Web.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Configuration;

public class BillingConfigurationTests
{
    private const string LiveSecretKey = "sk_live_51LiveSecretNeverShown";
    private const string TestSecretKey = "sk_test_51TestSecretNeverShown";

    private static readonly Dictionary<string, string?> AllPrices = new()
    {
        ["Billing:Prices:Starter"] = "price_1StarterLive",
        ["Billing:Prices:Pro"] = "price_1ProLive",
        ["Billing:Prices:Scale"] = "price_1ScaleLive",
    };

    private static readonly Dictionary<string, string?> BasePrices = new()
    {
        ["Features:Base31Checkout"] = "true",
        ["Billing:Base31:Prices:host"] = "price_base_host",
        ["Billing:Base31:Prices:extra-home"] = "price_base_extra",
        ["Billing:Base31:Prices:agency"] = "price_base_agency",
    };

    [Theory]
    [InlineData("Production", "test", true, TestSecretKey, false)]
    [InlineData("Staging", "production", true, TestSecretKey, false)]
    [InlineData("Staging", "test", true, LiveSecretKey, false)]
    [InlineData("Staging", "test", false, TestSecretKey, false)]
    [InlineData("Staging", "test", true, TestSecretKey, true)]
    public void SandboxPreparation_RequiresExplicitTestEnvironment(string environment, string railway, bool enabled, string key, bool expected)
    {
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns(environment);
        var config = With(new Dictionary<string, string?>
        {
            ["RAILWAY_ENVIRONMENT_NAME"] = railway,
            ["Billing:Base31:PrepareSandbox"] = enabled.ToString(),
            ["Stripe:SecretKey"] = key,
        });
        Assert.Equal(expected, Casazen.Web.HostedServices.BaseSandboxCatalog.Requested(host.Object, config));
    }

    [Fact]
    public void Startup_Base31Only_DoesNotRequireRetiredPlansOrOptionalExtras()
    {
        var config = With(LiveKeys(), BasePrices);
        using var provider = BuildProvider(Environments.Production, config);
        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    public void Startup_Base31ExcludesVatWithoutChangingInclusiveLegacyPlans()
    {
        var config = With(LiveKeys(), AllPrices, BasePrices, new Dictionary<string, string?>
        {
            ["Billing:PricesIncludeVat"] = "true",
            ["Billing:Base31:PricesIncludeVat"] = "false",
        });
        using var provider = BuildProvider(Environments.Production, config);
        provider.GetRequiredService<IStartupValidator>().Validate();
        Assert.True(Base31Offer.Purchasable(config, "host"));
        Assert.Equal("true", config["Billing:PricesIncludeVat"]);
    }

    [Fact]
    public void Startup_Base31WithExistingContracts_StillRecognizesCurrentAndPreviousPrices()
    {
        var config = With(LiveKeys(), BasePrices, new Dictionary<string, string?>
        {
            ["Billing:Prices:Pro"] = "price_existing",
            ["Billing:PreviousPrices:Pro:0"] = "price_archived",
        });
        using var provider = BuildProvider(Environments.Production, config);
        provider.GetRequiredService<IStartupValidator>().Validate();
        Assert.Equal(PlanTier.Pro, BillingPrices.TierOf(config, "price_existing"));
        Assert.Equal(PlanTier.Pro, BillingPrices.TierOf(config, "price_archived"));
        Assert.Null(BillingPrices.TierOf(config, "price_base_host"));
    }

    [Fact]
    public void Startup_Base31WithDesignatedPreviousOffer_RequiresThePreviousCatalogue()
    {
        var config = With(LiveKeys(), BasePrices, new Dictionary<string, string?>
        {
            ["Billing:PreviousOfferSubjects:0"] = "example-invited-subject",
        });
        using var provider = BuildProvider(Environments.Production, config);
        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
        var failure = Assert.Single(ex.Failures);
        Assert.Contains("Billing__Prices__Starter, Billing__Prices__Pro, Billing__Prices__Scale", failure);
        Assert.DoesNotContain("example-invited-subject", failure);
    }

    [Theory]
    [InlineData("Billing:Base31:Prices:host", "")]
    [InlineData("Billing:Base31:Prices:extra-home", "price_PLACEHOLDER_extra")]
    [InlineData("Billing:Base31:Prices:agency", "price_base_host")]
    [InlineData("Billing:Base31:Prices:ai", "price_1ProLive")]
    [InlineData("Billing:Base31:Prices:sdi", "prod_sdi")]
    [InlineData("Billing:Base31:Prices:ai-topup", "price_base_agency")]
    [InlineData("Billing:PricesIncludeVat", "true")]
    [InlineData("Billing:Base31:PricesIncludeVat", "true")]
    public void Startup_Base31WithInvalidPricing_RejectsEvenWithValidLegacyPlans(string key, string value)
    {
        var config = With(LiveKeys(), AllPrices, BasePrices, new Dictionary<string, string?> { [key] = value });
        using var provider = BuildProvider(Environments.Production, config);
        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.Contains(ex.Failures, issue => issue.Contains(key.Replace(":", "__"), StringComparison.Ordinal));
        Assert.All(ex.Failures, issue => Assert.DoesNotContain(LiveSecretKey, issue));
    }

    [Fact]
    public void Startup_Base31Off_IgnoresStagedBasePrices()
    {
        var config = With(LiveKeys(), AllPrices, new Dictionary<string, string?>
        {
            ["Features:Base31Checkout"] = "false",
            ["Billing:Base31:Prices:host"] = "price_1ProLive",
        });
        using var provider = BuildProvider(Environments.Production, config);
        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    public void CheckoutTariffRotation_PreservesExistingSubscriptionPriceMapping()
    {
        var config = With(AllPrices, new Dictionary<string, string?> { ["Billing:CheckoutPrices:Pro"] = "price_new" });
        Assert.Equal("price_new", BillingPrices.Resolve(config, PlanTier.Pro));
        Assert.Equal(PlanTier.Pro, BillingPrices.TierOf(config, "price_new"));
        Assert.Equal(PlanTier.Pro, BillingPrices.TierOf(config, "price_1ProLive"));
    }

    [Fact]
    public void Startup_ProductionWithLiveKeyAndCommittedAppsettingsWithoutPriceIds_FailsNamingEveryPlan()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindSolutionRoot(), "Casazen.Web", "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stripe:SecretKey"] = LiveSecretKey,
                ["Stripe:PublishableKey"] = "pk_live_51Publishable",
            })
            .Build();
        using var provider = BuildProvider(Environments.Production, configuration);

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        var failure = Assert.Single(ex.Failures);
        Assert.Contains("Billing__Prices__Starter, Billing__Prices__Pro, Billing__Prices__Scale", failure);
        Assert.DoesNotContain(LiveSecretKey, failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("price_PLACEHOLDER_pro")]
    [InlineData("price_YOUR_PRO_PRICE")]
    [InlineData("prod_1ProductNotAPrice")]
    public void Startup_ProductionWithOnePlanWithoutValidPriceId_FailsNamingThatPlan(string proPrice)
    {
        using var provider = BuildProvider(
            Environments.Production,
            With(LiveKeys(), AllPrices, new Dictionary<string, string?> { ["Billing:Prices:Pro"] = proPrice }));

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        var failure = Assert.Single(ex.Failures);
        Assert.Contains("Billing__Prices__Pro", failure);
        Assert.DoesNotContain("Billing__Prices__Starter", failure);
    }

    [Fact]
    public void Startup_ProductionWithSamePriceIdOnTwoPlans_Fails()
    {
        using var provider = BuildProvider(
            Environments.Production,
            With(LiveKeys(), AllPrices, new Dictionary<string, string?> { ["Billing:Prices:Scale"] = "price_1ProLive" }));

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(ex.Failures, f => f.Contains("Billing__Prices__Pro and Billing__Prices__Scale", StringComparison.Ordinal));
    }

    [Fact]
    public void Startup_ProductionWithLiveKeysAndEveryPriceId_Starts()
    {
        using var provider = BuildProvider(Environments.Production, With(LiveKeys(), AllPrices));

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    public void Startup_ProductionWithoutStripeKeys_DoesNotRequirePriceIds()
    {
        using var provider = BuildProvider(
            Environments.Production,
            With(new Dictionary<string, string?> { ["Stripe:SecretKey"] = "sk_test_YOUR_KEY", ["Stripe:PublishableKey"] = "pk_test_YOUR_KEY" }));

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Theory]
    [InlineData("Stripe:SecretKey", TestSecretKey, "Stripe__SecretKey")]
    [InlineData("Stripe:SecretKey", "rk_test_51Restricted", "Stripe__SecretKey")]
    [InlineData("Stripe:PublishableKey", "pk_test_51Publishable", "Stripe__PublishableKey")]
    public void Startup_ProductionWithTestModeKey_Fails(string key, string value, string variable)
    {
        using var provider = BuildProvider(Environments.Production, With(LiveKeys(), AllPrices, new Dictionary<string, string?> { [key] = value }));

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        var failure = Assert.Single(ex.Failures);
        Assert.Contains($"{variable} is a Stripe test-mode key but ASPNETCORE_ENVIRONMENT is Production", failure);
        Assert.DoesNotContain(value, failure);
    }

    [Theory]
    [InlineData("Staging", "Stripe:SecretKey", LiveSecretKey)]
    [InlineData("Staging", "Stripe:SecretKey", "rk_live_51Restricted")]
    [InlineData("Staging", "Stripe:PublishableKey", "pk_live_51Publishable")]
    [InlineData("Development", "Stripe:SecretKey", LiveSecretKey)]
    [InlineData("Testing", "Stripe:SecretKey", LiveSecretKey)]
    public void Startup_LiveModeKeyOutsideProduction_Fails(string environment, string key, string value)
    {
        using var provider = BuildProvider(environment, With(TestKeys(), new Dictionary<string, string?> { [key] = value }));

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        var failure = Assert.Single(ex.Failures);
        Assert.Contains($"is a Stripe live-mode key but ASPNETCORE_ENVIRONMENT is {environment}", failure);
        Assert.DoesNotContain(value, failure);
    }

    [Fact]
    public void Startup_StagingWithTestKeysAndNoPriceIds_Starts()
    {
        using var provider = BuildProvider(Environments.Staging, With(TestKeys()));

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Theory]
    [InlineData("sk_test_abc", StripeKeyMode.Test)]
    [InlineData("rk_test_abc", StripeKeyMode.Test)]
    [InlineData("pk_test_abc", StripeKeyMode.Test)]
    [InlineData(" sk_live_abc ", StripeKeyMode.Live)]
    [InlineData("rk_live_abc", StripeKeyMode.Live)]
    [InlineData("pk_live_abc", StripeKeyMode.Live)]
    [InlineData("whsec_abc", StripeKeyMode.Unknown)]
    [InlineData("SK_LIVE_abc", StripeKeyMode.Unknown)]
    [InlineData(null, StripeKeyMode.Unknown)]
    public void StripeKeyModesOf_Prefix_ReturnsMode(string? key, StripeKeyMode expected)
    {
        Assert.Equal(expected, StripeKeyModes.Of(key));
    }

    [Fact]
    public void BillingPricesResolve_PlaceholderOrEmpty_IsNotAPrice()
    {
        var configuration = Configuration(new()
        {
            ["Billing:Prices:Starter"] = "price_PLACEHOLDER_starter",
            ["Billing:Prices:Pro"] = " price_1Pro ",
            ["Billing:Prices:Scale"] = "",
        });

        Assert.Null(BillingPrices.Resolve(configuration, PlanTier.Starter));
        Assert.Equal("price_1Pro", BillingPrices.Resolve(configuration, PlanTier.Pro));
        Assert.Null(BillingPrices.Resolve(configuration, PlanTier.Scale));
        Assert.Equal(PlanTier.Pro, BillingPrices.TierOf(configuration, "price_1Pro"));
        Assert.Null(BillingPrices.TierOf(configuration, "price_PLACEHOLDER_starter"));
    }

    private static Dictionary<string, string?> LiveKeys() => new()
    {
        ["Stripe:SecretKey"] = LiveSecretKey,
        ["Stripe:PublishableKey"] = "pk_live_51Publishable",
    };

    private static Dictionary<string, string?> TestKeys() => new()
    {
        ["Stripe:SecretKey"] = TestSecretKey,
        ["Stripe:PublishableKey"] = "pk_test_51Publishable",
    };

    private static IConfiguration With(params Dictionary<string, string?>[] layers)
    {
        var values = new Dictionary<string, string?>();
        foreach (var layer in layers)
        {
            foreach (var (key, value) in layer)
                values[key] = value;
        }

        return Configuration(values);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static ServiceProvider BuildProvider(string environment, IConfiguration configuration)
    {
        var hostEnvironment = new Mock<IHostEnvironment>();
        hostEnvironment.SetupGet(e => e.EnvironmentName).Returns(environment);

        var services = new ServiceCollection();
        services.AddCasazenBillingConfiguration(configuration, hostEnvironment.Object);
        return services.BuildServiceProvider();
    }

    private static string FindSolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
    }
}
