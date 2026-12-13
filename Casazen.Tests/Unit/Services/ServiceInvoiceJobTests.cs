using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Casazen.Core.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Casazen.Web.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ServiceInvoiceJobTests
{
    [Theory]
    [InlineData(0, 2000, false)]
    [InlineData(5500, 1500, false)]
    [InlineData(5000, 1545, false)]
    [InlineData(22000, 0, false)]
    [InlineData(0, 2000, true)]
    [InlineData(0, 2000, false, true)]
    [InlineData(0, 2000, false, false, true)]
    public async Task SellerInvoicesThePayer_MonthlyCommissionIsNeverInvoicedTwice(int refunded, int fee, bool missingLocation, bool emailFailure = false, bool direct = false)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Completato);
        var now = s.Clock.GetUtcNow().UtcDateTime;
        var seller = await s.Db.Orgs.SingleAsync(o => o.Id == s.SupplierOrgId);
        seller.StripeConnectedAccountId = "acct_seller";
        seller.BillingCountry = "IT";
        (await s.Db.Orgs.SingleAsync(o => o.Id == s.HostOrgId)).BillingCountry = missingLocation ? null : "IT";
        var payment = new ServiceRequestPayment
        {
            ServiceRequestId = request.Id,
            SupplierOrgId = seller.Id,
            PayerOrgId = s.HostOrgId,
            AmountCents = 22000,
            CommissionPercent = 10m,
            ApplicationFeeCents = 2000,
            NetCents = 20000,
            Status = ServicePaymentStatus.Held,
            FundsModel = ServiceFundsModel.PlatformHeld,
            CapturedAt = now,
            BillingJson = "{}",
            BillingNextAttemptAt = now,
            ReleasedAt = missingLocation ? now : null,
        };
        if (direct)
        {
            payment.FundsModel = ServiceFundsModel.DirectCharge;
            payment.Status = ServicePaymentStatus.Paid;
            payment.PaidAt = now;
            payment.PaidVia = ServicePaymentChannel.Stripe;
            payment.CapturedAt = null;
            payment.ConnectedAccountId = "acct_seller";
            seller.StripeConnectedAccountId = "acct_new";
        }
        s.Db.ServiceRequestPayments.Add(payment);
        await s.Db.SaveChangesAsync();

        var client = new Mock<IStripeClient>();
        client.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        var lines = new Dictionary<string, long>();
        var recipients = new Dictionary<string, string>();
        var credits = new List<long>();
        string Seller(RequestOptions r) => r.StripeAccount ?? "platform";
        void MockRequest<T>(Func<BaseOptions, RequestOptions, T> act) where T : IStripeEntity
        {
            client.Setup(c => c.RequestAsync<T>(It.IsAny<HttpMethod>(), It.IsAny<string>(), It.IsAny<BaseOptions>(),
                It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((HttpMethod _, string _, BaseOptions o, RequestOptions r, CancellationToken _) => act(o, r));
        }
        MockRequest<Customer>((o, r) =>
        {
            recipients.Add(Seller(r), ((CustomerCreateOptions)o).Email);
            return new Customer { Id = $"cus_{Seller(r)}" };
        });
        MockRequest<InvoiceItem>((o, r) =>
        {
            var line = Assert.IsType<InvoiceItemCreateOptions>(o);
            Assert.Equal("inclusive", line.TaxBehavior);
            lines.Add(Seller(r), line.Amount!.Value);
            return new InvoiceItem { Id = "ii_test" };
        });
        MockRequest<Invoice>((o, r) =>
        {
            var account = Seller(r);
            if (emailFailure && r.IdempotencyKey!.EndsWith("-send", StringComparison.Ordinal))
                throw new StripeException("Email unavailable");
            if (o is InvoiceCreateOptions draft)
            {
                Assert.False(draft.AutoAdvance);
                Assert.Equal("send_invoice", draft.CollectionMethod);
                Assert.True(draft.AutomaticTax.Enabled);
            }
            if (o is InvoicePayOptions pay)
                Assert.True(pay.PaidOutOfBand);
            var total = lines.GetValueOrDefault(account);
            return new Invoice
            {
                Id = $"in_{account}",
                CustomerId = $"cus_{account}",
                Number = $"number-{account}",
                Status = o is InvoicePayOptions ? "paid" : o is InvoiceFinalizeOptions ? "open" : "draft",
                Total = total,
                AmountRemaining = total,
                Currency = "eur",
                Lines = new() { Data = total == 0 ? [] : [new()] },
                AutomaticTax = new() { Status = "complete" },
            };
        });
        MockRequest<CreditNote>((o, r) =>
        {
            Assert.Equal("acct_seller", Seller(r));
            var note = Assert.IsType<CreditNoteCreateOptions>(o);
            Assert.Equal(note.Amount, note.OutOfBandAmount);
            Assert.Null(note.RefundAmount);
            credits.Add(note.Amount!.Value);
            return new CreditNote { Id = "cn_1" };
        });
        var delegation = new Mock<IFiscalDelegationService>();
        delegation.Setup(g => g.GetAsync(seller.Id, default)).ReturnsAsync(new FiscalDelegationState(false, false, null, null));
        var electronic = new SellerElectronicInvoices(s.Db, delegation.Object, TaxRuleCatalogs.Resolver(),
            Mock.Of<IFatturaPaXmlBuilder>(), new Mock<ISdiEInvoiceProvider>(MockBehavior.Strict).Object,
            new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), s.Clock);
        var job = new ServiceInvoiceJob(s.Db, s.Clock, NullLogger<ServiceInvoiceJob>.Instance, electronic, client.Object);
        await job.ExecuteAsync(default);
        if (missingLocation)
        {
            // PlatformCommissionClosing is the sole issuer of the monthly platform invoice.
            Assert.Empty(lines);
            Assert.True(ServiceBilling.Read((await s.Db.ServiceRequestPayments.SingleAsync()).BillingJson)!.RequiresAttention);
            (await s.Db.Orgs.SingleAsync(o => o.Id == s.HostOrgId)).BillingCountry = "IT";
            await s.Db.SaveChangesAsync();
            s.Clock.Advance(TimeSpan.FromMinutes(31));
            await job.ExecuteAsync(default);
            Assert.Equal(22000, lines["acct_seller"]);
            Assert.Equal("host@test.com", recipients["acct_seller"]);
            Assert.Null((await s.Db.ServiceRequestPayments.SingleAsync()).BillingNextAttemptAt);
            return;
        }
        Assert.Equal(22000, lines["acct_seller"]);
        Assert.Equal("host@test.com", recipients["acct_seller"]);
        Assert.Single(lines);
        var settled = await s.Db.ServiceRequestPayments.SingleAsync();
        var manual = Assert.Single(ServiceBilling.Read(settled.BillingJson)!.Documents);
        Assert.Equal("manual", manual.Status);
        Assert.Null(manual.ProtectedSubmission);
        if (emailFailure)
        {
            var recorded = ServiceBilling.Read(settled.BillingJson)!;
            Assert.True(recorded.RequiresAttention);
            Assert.False(recorded.Sale.Sent);
            Assert.NotNull(recorded.Sale.Number);
            Assert.NotNull(settled.BillingNextAttemptAt);
            return;
        }
        settled.RefundedCents = refunded;
        if (refunded > 0)
            s.Db.ServiceRequestPaymentRefunds.Add(new ServiceRequestPaymentRefund
            {
                ServiceRequestPaymentId = settled.Id,
                Status = ServicePaymentRefundStatus.Succeeded,
                AmountCents = refunded,
                ApplicationFeeRefundedCents = SupplierCommission.FeeRefundedCents(
                    settled.ApplicationFeeCents, settled.AmountCents, refunded),
            });
        if (fee > 0)
            settled.ReleasedAt = now;
        await s.Db.SaveChangesAsync();
        s.Clock.Advance(TimeSpan.FromMinutes(16));
        await job.ExecuteAsync(default);
        await job.ExecuteAsync(default);
        Assert.DoesNotContain("platform", lines.Keys);
        Assert.DoesNotContain("platform", recipients.Keys);
        Assert.Equal(refunded, credits.Sum());
        Assert.Null((await s.Db.ServiceRequestPayments.SingleAsync()).BillingNextAttemptAt);
    }
}
