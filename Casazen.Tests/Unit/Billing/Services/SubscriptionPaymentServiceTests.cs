using Casazen.Core.Billing.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Billing.External;
using Casazen.Infrastructure.Billing.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Billing.Services;

public class SubscriptionPaymentServiceTests
{
    private const string Customer = "cus_quokka";
    private static readonly PaymentCard Visa = new("pm_visa", "card", "visa", "4242", 12, 2030);

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"subscription-payments-{Guid.NewGuid()}")
        .Options);

    private readonly Mock<IStripeCustomerBilling> _stripe = new(MockBehavior.Strict);
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Stripe:SecretKey"] = "sk_test_fake",
        ["Stripe:PublishableKey"] = "pk_test_fake",
    };

    private SubscriptionPaymentService Service() => new(_db, _stripe.Object,
        new ConfigurationBuilder().AddInMemoryCollection(_settings).Build(), NullLogger<SubscriptionPaymentService>.Instance);

    [Fact]
    public async Task SummaryAsync_ReadsTheCustomerOfTheOrg()
    {
        var org = await SeedOrgAsync(Customer);
        var state = new SubscriptionPaymentState(Visa, true, []);
        _stripe.Setup(s => s.ReadAsync(Customer, It.IsAny<CancellationToken>())).ReturnsAsync(state);

        var paid = new PaidSubscriptionInvoice("CZ-01", 1200, "eur", DateTime.UtcNow, null);
        _stripe.Setup(s => s.ListPaidAsync(Customer, It.IsAny<CancellationToken>())).ReturnsAsync([paid]);

        var summary = await Service().SummaryAsync(org.Id, default);

        Assert.Equal(paid, Assert.Single(summary.PaidInvoices!));

        Assert.Same(state, summary.State);
        Assert.Equal("pk_test_fake", summary.PublishableKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task SummaryAsync_OrgWithoutStripeCustomer_IsAConflict(string? customer)
    {
        var org = await SeedOrgAsync(customer);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => Service().SummaryAsync(org.Id, default));

        Assert.Equal(SubscriptionPaymentService.NoCustomerCode, error.Code);
    }

    [Fact]
    public async Task StartCardSetupAsync_WithoutPublishableKey_IsUnavailable()
    {
        var org = await SeedOrgAsync(Customer);
        _settings["Stripe:PublishableKey"] = null;

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => Service().StartCardSetupAsync(org.Id, default));

        Assert.Equal(SubscriptionPaymentService.UnavailableCode, error.Code);
    }

    [Fact]
    public async Task StartCardSetupAsync_CreatesASetupIntentForTheOrgCustomer()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.CreateSetupIntentAsync(Customer, org.Id, It.IsAny<CancellationToken>())).ReturnsAsync(("seti_1", "seti_1_secret"));

        var setup = await Service().StartCardSetupAsync(org.Id, default);

        Assert.Equal(new CardSetup("seti_1", "seti_1_secret", "pk_test_fake"), setup);
    }

    [Fact]
    public async Task SaveCardAsync_ConfirmedSetupOfTheOrg_BecomesTheDefault()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetSetupIntentAsync("seti_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeSetupAttempt("seti_1", Customer, "succeeded", "pm_new", org.Id.ToString()));
        _stripe.Setup(s => s.MakeDefaultAsync(Customer, "pm_new", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _stripe.Setup(s => s.ReadAsync(Customer, It.IsAny<CancellationToken>())).ReturnsAsync(new SubscriptionPaymentState(Visa, true, []));

        var summary = await Service().SaveCardAsync(org.Id, " seti_1 ", default);

        Assert.True(summary.State.AutomaticCharge);
        _stripe.Verify(s => s.MakeDefaultAsync(Customer, "pm_new", It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<string, string?, string?, string?> ForeignOrUnconfirmedSetups => new()
    {
        { "requires_payment_method", Customer, "pm_new", "own" },
        { "succeeded", "cus_other", "pm_new", "own" },
        { "succeeded", Customer, null, "own" },
        { "succeeded", Customer, "pm_new", "other" },
        { "succeeded", Customer, "pm_new", null },
    };

    [Theory]
    [MemberData(nameof(ForeignOrUnconfirmedSetups))]
    public async Task SaveCardAsync_SetupNotConfirmedForThisOrg_SavesNothing(string status, string? customer, string? method, string? owner)
    {
        var org = await SeedOrgAsync(Customer);
        var ownerId = owner switch { "own" => org.Id.ToString(), "other" => Guid.NewGuid().ToString(), _ => null };
        _stripe.Setup(s => s.GetSetupIntentAsync("seti_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeSetupAttempt("seti_1", customer, status, method, ownerId));

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => Service().SaveCardAsync(org.Id, "seti_1", default));

        Assert.Equal(SubscriptionPaymentService.SetupInvalidCode, error.Code);
        _stripe.Verify(s => s.MakeDefaultAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveCardAsync_UnknownSetup_SavesNothing()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetSetupIntentAsync("seti_gone", It.IsAny<CancellationToken>())).ReturnsAsync((StripeSetupAttempt?)null);

        await Assert.ThrowsAsync<DomainRuleException>(() => Service().SaveCardAsync(org.Id, "seti_gone", default));
    }

    [Fact]
    public async Task PayInvoiceAsync_OpenInvoiceOfTheOrg_IsChargedOnTheSavedCard()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetInvoiceAsync("in_1", It.IsAny<CancellationToken>())).ReturnsAsync(new StripeInvoiceState("in_1", Customer, "open", 4392));
        _stripe.Setup(s => s.ReadAsync(Customer, It.IsAny<CancellationToken>())).ReturnsAsync(new SubscriptionPaymentState(Visa, false, []));
        _stripe.Setup(s => s.PayAsync("in_1", "pm_visa", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvoicePaymentResult(InvoicePaymentOutcome.RequiresAction, "pi_secret"));

        var result = await Service().PayInvoiceAsync(org.Id, "in_1", default);

        Assert.Equal(InvoicePaymentOutcome.RequiresAction, result.Outcome);
        Assert.Equal("pi_secret", result.ClientSecret);
    }

    [Fact]
    public async Task PayInvoiceAsync_AlreadyPaid_ChargesNothing()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetInvoiceAsync("in_1", It.IsAny<CancellationToken>())).ReturnsAsync(new StripeInvoiceState("in_1", Customer, "paid", 0));

        var result = await Service().PayInvoiceAsync(org.Id, "in_1", default);

        Assert.Equal(InvoicePaymentOutcome.Paid, result.Outcome);
        _stripe.Verify(s => s.PayAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<string?, string, long> NotPayableInvoices => new()
    {
        { "cus_other", "open", 4392 },
        { "cus_other", "paid", 0 },
        { Customer, "void", 4392 },
        { Customer, "draft", 4392 },
        { Customer, "open", 0 },
    };

    [Theory]
    [MemberData(nameof(NotPayableInvoices))]
    public async Task PayInvoiceAsync_InvoiceNotOpenForThisOrg_IsAConflict(string? customer, string status, long remaining)
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetInvoiceAsync("in_1", It.IsAny<CancellationToken>())).ReturnsAsync(new StripeInvoiceState("in_1", customer, status, remaining));

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => Service().PayInvoiceAsync(org.Id, "in_1", default));

        Assert.Equal(SubscriptionPaymentService.NotPayableCode, error.Code);
    }

    [Fact]
    public async Task PayInvoiceAsync_WithoutCard_AsksForOne()
    {
        var org = await SeedOrgAsync(Customer);
        _stripe.Setup(s => s.GetInvoiceAsync("in_1", It.IsAny<CancellationToken>())).ReturnsAsync(new StripeInvoiceState("in_1", Customer, "open", 4392));
        _stripe.Setup(s => s.ReadAsync(Customer, It.IsAny<CancellationToken>())).ReturnsAsync(new SubscriptionPaymentState(null, false, []));

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => Service().PayInvoiceAsync(org.Id, "in_1", default));

        Assert.Equal(SubscriptionPaymentService.NoCardCode, error.Code);
    }

    [Fact]
    public async Task PayInvoiceAsync_InactiveOrg_IsAConflict()
    {
        var org = await SeedOrgAsync(Customer, active: false);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => Service().PayInvoiceAsync(org.Id, "in_1", default));

        Assert.Equal(SubscriptionPaymentService.NoCustomerCode, error.Code);
    }

    private async Task<OrgEntity> SeedOrgAsync(string? customerId, bool active = true)
    {
        var org = new OrgEntity
        {
            Name = "Paying Org",
            Slug = $"paying-{Guid.NewGuid():N}",
            DisplayName = "Paying Org",
            ContactEmail = "billing@example.com",
            StripeCustomerId = customerId,
            IsActive = active,
        };
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();
        return org;
    }
}
