using System.Runtime.CompilerServices;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Fiscal.External;
using Casazen.Infrastructure.Fiscal.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Fiscal.Services;

public class PlatformInvoiceReconciliationTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 4, 40, 0, DateTimeKind.Utc);

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"platform-reconciliation-{Guid.NewGuid()}")
        .Options);

    private readonly Mock<IStripeBillingService> _billing = new();
    private readonly Mock<IPlatformInvoiceService> _invoices = new();
    private readonly Mock<IFeatureFlags> _flags = new();
    private readonly List<Invoice> _stripe = [];

    public PlatformInvoiceReconciliationTests()
    {
        _flags.Setup(f => f.IsEnabled(FeatureFlags.PlatformChargeInvoices)).Returns(true);
        _billing.Setup(b => b.CollectedInvoiceAmountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _stripe.Single(i => i.Id == id).Total);
        _invoices.Setup(s => s.RecordPaidInvoiceAsync(It.IsAny<Invoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Invoice invoice, OrgEntity org, CancellationToken _) =>
            {
                var bill = new PlatformInvoice
                {
                    OrgId = org.Id,
                    StripeInvoiceId = invoice.Id,
                    VatTreatment = PlatformInvoiceVatTreatments.Taxed,
                    SdiStatus = PlatformInvoiceSdiStatuses.Pending,
                };
                _db.PlatformInvoices.Add(bill);
                return bill;
            });
    }

    [Fact]
    public async Task RunAsync_RecordsOnlySettledFullyCollectedInvoicesTheWebhookMissed()
    {
        var org = await SeedOrgAsync("cus_missed");
        var missed = Paid("in_missed", org.StripeCustomerId!, paidDaysAgo: 10);
        var recent = Paid("in_recent", org.StripeCustomerId!, paidDaysAgo: 1);
        var credited = Paid("in_credited", org.StripeCustomerId!, paidDaysAgo: 10);
        credited.AmountPaid = 0;
        var known = Paid("in_known", org.StripeCustomerId!, paidDaysAgo: 10);
        var stranger = Paid("in_stranger", "cus_nobody", paidDaysAgo: 10);
        _stripe.AddRange([missed, recent, credited, known, stranger]);
        _db.PlatformInvoices.Add(new PlatformInvoice { OrgId = org.Id, StripeInvoiceId = known.Id, VatTreatment = PlatformInvoiceVatTreatments.Taxed });
        await _db.SaveChangesAsync();

        var recorded = await Reconciliation().RunAsync(default);

        Assert.Equal(1, recorded);
        _invoices.Verify(s => s.RecordPaidInvoiceAsync(It.Is<Invoice>(i => i.Id == missed.Id), It.Is<OrgEntity>(o => o.Id == org.Id), It.IsAny<CancellationToken>()), Times.Once);
        _invoices.Verify(s => s.RecordPaidInvoiceAsync(It.Is<Invoice>(i => i.Id != missed.Id), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()), Times.Never);
        _invoices.Verify(s => s.SubmitToSdiAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(2, await _db.PlatformInvoices.CountAsync());
    }

    [Fact]
    public async Task RunAsync_SecondRun_RecordsNothingAgain()
    {
        var org = await SeedOrgAsync("cus_twice");
        _stripe.Add(Paid("in_once", org.StripeCustomerId!, paidDaysAgo: 5));

        Assert.Equal(1, await Reconciliation().RunAsync(default));
        Assert.Equal(0, await Reconciliation().RunAsync(default));
    }

    [Fact]
    public async Task RunAsync_ResolvesTheOrgFromTheCheckoutTag()
    {
        var org = await SeedOrgAsync(customerId: null);
        var topUp = Paid("in_topup", "cus_guest_checkout", paidDaysAgo: 5);
        topUp.Metadata = PlatformInvoiceOrigins.Tag(PlatformInvoiceOrigins.AiCredit, org.Id);
        _stripe.Add(topUp);

        Assert.Equal(1, await Reconciliation().RunAsync(default));
        _invoices.Verify(s => s.RecordPaidInvoiceAsync(topUp, It.Is<OrgEntity>(o => o.Id == org.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_FlagOff_DoesNotReadStripe()
    {
        _flags.Setup(f => f.IsEnabled(FeatureFlags.PlatformChargeInvoices)).Returns(false);
        var reader = new Mock<IStripePaidInvoiceReader>(MockBehavior.Strict);

        Assert.Equal(0, await Reconciliation(reader.Object).RunAsync(default));
    }

    private PlatformInvoiceReconciliation Reconciliation(IStripePaidInvoiceReader? reader = null) => new(
        _db, _billing.Object, _invoices.Object, reader ?? new ListReader(_stripe), _flags.Object, new FixedClock(Now),
        NullLogger<PlatformInvoiceReconciliation>.Instance);

    private static Invoice Paid(string id, string customerId, int paidDaysAgo) => new()
    {
        Id = id,
        CustomerId = customerId,
        Status = "paid",
        Total = 4392,
        AmountPaid = 4392,
        AmountRemaining = 0,
        Created = Now.AddDays(-paidDaysAgo - 1),
        StatusTransitions = new InvoiceStatusTransitions { PaidAt = Now.AddDays(-paidDaysAgo) },
    };

    private async Task<OrgEntity> SeedOrgAsync(string? customerId)
    {
        var org = new OrgEntity
        {
            Name = "Reconciled Org",
            Slug = $"reconciled-{Guid.NewGuid():N}",
            DisplayName = "Reconciled Org",
            ContactEmail = "billing@example.com",
            StripeCustomerId = customerId,
        };
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();
        return org;
    }

    private sealed class ListReader(IEnumerable<Invoice> invoices) : IStripePaidInvoiceReader
    {
        public async IAsyncEnumerable<Invoice> ListPaidSinceAsync(DateTime createdSince, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var invoice in invoices.Where(i => i.Created >= createdSince))
            {
                await Task.Yield();
                yield return invoice;
            }
        }
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
