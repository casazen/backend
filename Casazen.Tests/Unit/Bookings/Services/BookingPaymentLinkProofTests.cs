using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class BookingPaymentLinkProofTests
{
    private static readonly Guid OrgA = Guid.Parse("4f1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a51");
    private const string Account = "acct_host_a";

    [Fact]
    public async Task BookingPaymentLink_TokenOpensOnlyItsBooking_Test()
    {
        var h = new Harness();
        var first = await h.SeedHostBookingAsync(total: 300.00m);
        var second = await h.SeedHostBookingAsync(total: 150.00m);

        var firstLink = await h.LinkAsync(first);
        var secondLink = await h.LinkAsync(second);
        Assert.Equal(300.00m, firstLink.Amount);
        Assert.Equal(150.00m, secondLink.Amount);
        Assert.True(firstLink.EmailQueued);
        var firstToken = TokenOf(firstLink.Url);
        var secondToken = TokenOf(secondLink.Url);

        var session = await h.Outcomes().ResumePaymentAsync(first, firstToken);
        Assert.Equal(h.ClientSecretOf(30000), session.ClientSecret);
        Assert.Equal(Account, session.StripeAccountId);
        Assert.Equal(CheckoutOutcomeState.AwaitingPayment, (await h.Outcomes().GetOutcomeAsync(first, firstToken)).State);

        await Assert.ThrowsAsync<NotFoundException>(() => h.Outcomes().GetOutcomeAsync(second, firstToken));
        await Assert.ThrowsAsync<NotFoundException>(() => h.Outcomes().ResumePaymentAsync(second, firstToken));
        Assert.Equal(h.ClientSecretOf(15000), (await h.Outcomes().ResumePaymentAsync(second, secondToken)).ClientSecret);

        var newLink = await h.LinkAsync(first);
        var newToken = TokenOf(newLink.Url);
        Assert.NotEqual(firstToken, newToken);
        await Assert.ThrowsAsync<NotFoundException>(() => h.Outcomes().ResumePaymentAsync(first, firstToken));
        await Assert.ThrowsAsync<NotFoundException>(() => h.Outcomes().GetOutcomeAsync(first, firstToken));
        Assert.NotNull((await h.Outcomes().ResumePaymentAsync(first, newToken)).ClientSecret);

        await using var read = h.NewDb(null);
        var stored = await read.Bookings.AsNoTracking().SingleAsync(b => b.Id == first);
        Assert.NotEqual(newToken, stored.CheckoutTokenHash);
        Assert.Equal(CheckoutOutcomes.HashToken(newToken), stored.CheckoutTokenHash);
        Assert.Equal(HostPaymentArrangement.PaymentLink, stored.HostPaymentArrangement);
        Assert.NotNull(stored.PaymentLinkSentAt);
    }

    [Fact]
    public async Task BookingPaymentLink_OnlyCreated_IsNotEmailed_Test()
    {
        var h = new Harness();
        var booking = await h.SeedHostBookingAsync(total: 300.00m);

        await using var db = h.NewDb(new HostTenant(OrgA));
        var link = await h.Service(db).CreateAsync(booking, new BookingPaymentLinkOptions(null, null, Send: false), CancellationToken.None);

        Assert.False(link.EmailQueued);
        Assert.NotNull(await h.Outcomes().ResumePaymentAsync(booking, TokenOf(link.Url)));
    }

    /// <summary>
    /// PROOF TEST: money rule. The host records a receipt by hand on a booking whose guest has a payment link: the open PaymentIntent of the
    /// link is cancelled on Stripe (under the same lock) and its row marked Canceled, so a page the guest already has open cannot collect the
    /// balance a second time. While the guest is paying (the PaymentIntent is processing, or succeeded and not recorded yet) the receipt waits
    /// instead, and nothing is cancelled or written.
    /// </summary>
    [Fact]
    public async Task ManualReceipt_OnABookingWithAPaymentLink_CancelsTheOpenIntent_AndWaitsForAPaymentInProgress_Test()
    {
        var h = new Harness();
        var booking = await h.SeedHostBookingAsync(total: 300.00m);
        await h.LinkAsync(booking);
        var intentId = h.LastIntentId;

        h.SetIntentStatus(intentId, "processing");
        var waiting = await Assert.ThrowsAsync<DomainConflictException>(() => h.RecordCashAsync(booking, 100m, "receipt-1"));
        Assert.Equal("payment_in_progress", waiting.Code);
        Assert.Empty(h.CancelledIntents);
        await using (var read = h.NewDb(null))
        {
            var link = await read.Payments.AsNoTracking().SingleAsync();
            Assert.Equal(PaymentStatus.Pending, link.Status);
        }

        h.SetIntentStatus(intentId, "requires_payment_method");
        var receipt = await h.RecordCashAsync(booking, 100m, "receipt-2");
        Assert.True(receipt.Created);
        Assert.Equal(PaymentStatus.Completed, receipt.Payment.Status);
        Assert.Equal(intentId, Assert.Single(h.CancelledIntents));
        await using (var read = h.NewDb(null))
        {
            var rows = await read.Payments.AsNoTracking().Where(p => p.BookingId == booking).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(PaymentStatus.Canceled, rows.Single(p => p.StripePaymentIntentId == intentId).Status);
            Assert.Equal(PaymentStatus.Completed, rows.Single(p => p.StripePaymentIntentId == null).Status);
        }

        var again = await h.RecordCashAsync(booking, 100m, "receipt-2");
        Assert.False(again.Created);
        Assert.Single(h.CancelledIntents);
    }

    /// <summary>
    /// PROOF TEST: money rule (E08/F02/US01/T01). A confirmed booking of the booking site paid at its deadline ("Paga alla scadenza") whose card has not been
    /// charged yet is collected by the deadline charge, on the whole total, and that charge knows nothing of a link: a link paid next to it would be a double
    /// payment. The link is refused (<c>payment_link_unavailable</c>) while the deadline charge is waiting or failed, and nothing is made on Stripe; once it is
    /// collected, the balance a raised price leaves can have its link.
    /// </summary>
    [Fact]
    public async Task BookingPaymentLink_OnADirectBookingPaidAtItsDeadline_IsRefusedUntilTheDeadlineChargeIsCollected_Test()
    {
        var h = new Harness();

        var waiting = await h.SeedBookingAsync(
            total: 300.00m,
            configure: AtItsDeadline,
            payments: [DeferredRow("seti_1", PaymentStatus.Pending, intentId: null)]);
        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => h.LinkAsync(waiting));
        Assert.Equal(BookingPaymentLinkErrorCodes.Unavailable, refused.Code);

        var failed = await h.SeedBookingAsync(
            total: 300.00m,
            configure: AtItsDeadline,
            payments: [DeferredRow("seti_2", PaymentStatus.Failed, intentId: "pi_failed")]);
        refused = await Assert.ThrowsAsync<DomainRuleException>(() => h.LinkAsync(failed));
        Assert.Equal(BookingPaymentLinkErrorCodes.Unavailable, refused.Code);

        Assert.Equal(string.Empty, h.LastIntentId);
        await using (var read = h.NewDb(null))
        {
            var rows = await read.Payments.AsNoTracking().ToListAsync();
            Assert.DoesNotContain(rows, p => p.Description == BookingPaymentLinkService.PaymentDescription);
            Assert.All(await read.Bookings.AsNoTracking().ToListAsync(), b => Assert.Null(b.PaymentLinkSentAt));
        }

        var collected = await h.SeedBookingAsync(
            total: 380.00m,
            configure: AtItsDeadline,
            payments: [DeferredRow("seti_3", PaymentStatus.Completed, intentId: "pi_collected")]);
        var link = await h.LinkAsync(collected);
        Assert.Equal(80.00m, link.Amount);
    }

    private static void AtItsDeadline(Booking booking)
    {
        booking.Source = BookingSource.Direct;
        booking.PaymentOption = PaymentOption.OnCancellationDeadline;
        booking.HostPaymentArrangement = null;
        booking.StripeCustomerId = "cus_1";
        booking.StripePaymentMethodId = "pm_1";
    }

    private static Payment DeferredRow(string setupIntentId, PaymentStatus status, string? intentId) => new()
    {
        OrgId = OrgA,
        Amount = 300.00m,
        Status = status,
        Method = Casazen.Core.Entities.PaymentMethod.CreditCard,
        TransactionId = intentId ?? setupIntentId,
        StripePaymentIntentId = intentId,
        StripeAccountId = Account,
        Description = DeferredCharges.PaymentDescription,
        ProcessedAt = status == PaymentStatus.Completed ? new DateTime(2026, 11, 5, 6, 0, 0, DateTimeKind.Utc) : null,
        CreatedAt = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc),
        UpdatedAt = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc),
    };

    private static string TokenOf(string url)
    {
        var query = new Uri(url).Query;
        Assert.StartsWith("?token=", query, StringComparison.Ordinal);
        return Uri.UnescapeDataString(query["?token=".Length..]);
    }

    [Fact]
    public async Task GuestBalance_ReusesIntentAndProtectsAgainstAConcurrentManualReceipt()
    {
        var h = new Harness();
        var booking = await h.SeedBookingAsync(300m, b =>
        {
            b.Source = BookingSource.Direct;
            b.HostPaymentArrangement = HostPaymentArrangement.None;
            b.CheckoutTokenHash = "existing-checkout-proof";
        });
        await h.RecordCashAsync(booking, 100m, "deposit");

        await using var read = h.NewDb(new HostTenant(Guid.NewGuid()));
        var guest = h.Service(read);
        Assert.Null(await guest.ReadGuestBalanceAsync(Guid.NewGuid(), booking, CancellationToken.None));
        Assert.Equal(new GuestStayBalance(200m, 300m, "EUR", true, false, false),
            await guest.ReadGuestBalanceAsync(OrgA, booking, CancellationToken.None));

        var first = await guest.PrepareGuestBalanceAsync(OrgA, booking, CancellationToken.None);
        var intentId = h.LastIntentId;
        Assert.Equal(new GuestStayBalanceIntent(h.ClientSecretOf(20000), Account, 200m), first);

        read.ChangeTracker.Clear();
        var again = await guest.PrepareGuestBalanceAsync(OrgA, booking, CancellationToken.None);
        Assert.Equal(first, again);
        Assert.Equal(intentId, h.LastIntentId);
        var stay = await read.Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal("existing-checkout-proof", stay.CheckoutTokenHash);
        Assert.Equal(HostPaymentArrangement.None, stay.HostPaymentArrangement);
        Assert.Null(stay.PaymentLinkSentAt);

        h.SetIntentStatus(intentId, "processing");
        var processing = await Assert.ThrowsAsync<DomainConflictException>(
            () => h.RecordCashAsync(booking, 50m, "while-paying"));
        Assert.Equal("payment_in_progress", processing.Code);
        h.SetIntentStatus(intentId, "requires_payment_method");
        await h.RecordCashAsync(booking, 50m, "another-receipt");
        Assert.Equal(intentId, Assert.Single(h.CancelledIntents));

        read.ChangeTracker.Clear();
        var remaining = await guest.PrepareGuestBalanceAsync(OrgA, booking, CancellationToken.None);
        Assert.Equal(150m, remaining.Amount);
        Assert.NotEqual(first.ClientSecret, remaining.ClientSecret);
    }

    [Fact]
    public async Task GuestBalance_RefusesDeferredAndImportedPayments()
    {
        var h = new Harness();
        var deferred = await h.SeedBookingAsync(300m, AtItsDeadline,
            DeferredRow("seti_1", PaymentStatus.Pending, intentId: null));
        var imported = await h.SeedBookingAsync(300m, b =>
        {
            b.Source = BookingSource.Direct;
            b.OctorateReservationId = "external-stay";
        });
        await using var db = h.NewDb(null);
        var service = h.Service(db);

        Assert.Equal(new GuestStayBalance(300m, 300m, "EUR", false, true, false),
            await service.ReadGuestBalanceAsync(OrgA, deferred, CancellationToken.None));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.PrepareGuestBalanceAsync(OrgA, deferred, CancellationToken.None));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.PrepareGuestBalanceAsync(OrgA, imported, CancellationToken.None));
        Assert.Empty(h.LastIntentId);
    }

    [Fact]
    public async Task GuestBalance_ResumesTheExistingFailedDeadlineIntent()
    {
        var h = new Harness();
        var booking = await h.SeedBookingAsync(300m, b =>
        {
            AtItsDeadline(b);
            b.DeferredChargeFailedAt = new DateTime(2026, 11, 5, 6, 0, 0, DateTimeKind.Utc);
        }, DeferredRow("seti_1", PaymentStatus.Failed, intentId: "pi_deferred"));
        h.AddIntent(new PaymentIntent
        {
            Id = "pi_deferred",
            Status = "requires_action",
            Amount = 30000,
            ClientSecret = "existing_intent_secret",
        });

        await using var db = h.NewDb(null);
        var service = h.Service(db);
        Assert.Equal(new GuestStayBalance(300m, 300m, "EUR", true, false, false),
            await service.ReadGuestBalanceAsync(OrgA, booking, CancellationToken.None));
        Assert.Equal(new GuestStayBalanceIntent("existing_intent_secret", Account, 300m),
            await service.PrepareGuestBalanceAsync(OrgA, booking, CancellationToken.None));
        Assert.Empty(h.LastIntentId);
        Assert.Single(await db.Payments.ToListAsync());
    }

    [Fact]
    public async Task RecoveryReminder_ReusesCheckoutAndQueuesOnceForTheVersionShown()
    {
        var h = new Harness();
        var id = await h.SeedHostBookingAsync(202m);
        var original = await h.LinkAsync(id);
        await using var db = h.NewDb(new HostTenant(OrgA));
        var payment = await db.Payments.AsNoTracking().SingleAsync();
        var recovery = h.Recovery(db);
        var options = await recovery.OptionsAsync(id, payment.Id, default);
        var request = new PaymentRecoveryRequest(202m, "EUR", null, Guid.NewGuid(), Recipient: options.Recipient);
        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, false,
            request with { Recipient = "stale@example.test" }, default));
        Assert.Equal("link", options.Reminder);
        Assert.Null(options.Card);
        Assert.Equal("queued", (await recovery.ExecuteAsync(id, payment.Id, false, request, default)).Outcome);
        await recovery.ExecuteAsync(id, payment.Id, false, request, default);
        var email = Assert.Single(h.Reminders);
        var token = System.Text.RegularExpressions.Regex.Match(email.HtmlBody, @"token=(rem\.[a-zA-Z0-9_-]+)").Groups[1].Value;
        Assert.NotEmpty(token);
        Assert.Equal(h.ClientSecretOf(20200), (await h.Outcomes().ResumePaymentAsync(id, token)).ClientSecret);
        Assert.Equal(h.ClientSecretOf(20200), (await h.Outcomes().ResumePaymentAsync(id, TokenOf(original.Url))).ClientSecret);
        await h.LinkAsync(id);
        await Assert.ThrowsAsync<NotFoundException>(() => h.Outcomes().ResumePaymentAsync(id, token));
    }

    [Theory]
    [InlineData(202, 202, 0, true)]
    [InlineData(202, 202, 50, true)]
    [InlineData(230, 202, 0, false)]
    public async Task GuaranteedStay_OnlyTheOutstandingAuthorizedBalanceCanBeChargedOnce(
        int total, int authorized, int cash, bool eligible)
    {
        var h = new Harness();
        var id = await h.SeedBookingAsync(total, b =>
        {
            b.Source = BookingSource.Direct;
            b.PaymentOption = PaymentOption.OnSite;
            b.HostPaymentArrangement = null;
            b.StripeSetupIntentId = "seti_saved";
            b.StripeCustomerId = "cus_guest";
            b.StripePaymentMethodId = "pm_saved";
            b.CheckoutTokenHash = CheckoutOutcomes.HashToken("original");
        }, new Payment
        {
            Method = Casazen.Core.Entities.PaymentMethod.CashOnArrival,
            OrgId = OrgA,
            Amount = total,
            Status = PaymentStatus.Pending,
            StripeAccountId = Account,
            TransactionId = string.Empty,
        });
        h.SetupCard(id, "card", "cus_guest", authorized);
        if (cash > 0) await h.RecordCashAsync(id, cash, "receipt");
        await using var db = h.NewDb(new HostTenant(OrgA));
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.Status == PaymentStatus.Pending);
        Assert.Equal(total - cash, payment.Amount);
        var recovery = h.Recovery(db);
        var options = await recovery.OptionsAsync(id, payment.Id, default);
        Assert.Equal(eligible, options.Card != null);
        Assert.Empty(h.LastIntentId);
        var request = new PaymentRecoveryRequest(payment.Amount, "EUR", null, Guid.NewGuid(), options.Card?.Reference);
        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request with { Amount = 1 }, default));
        if (!eligible)
        {
            await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request, default));
            Assert.Empty(h.LastIntentId);
            return;
        }
        Assert.Equal("processing", (await recovery.ExecuteAsync(id, payment.Id, true, request, default)).Outcome);
        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request, default));
        Assert.Equal(1, h.Confirmations);
        Assert.Equal(h.LastIntentId, (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).StripePaymentIntentId);
    }

    [Theory]
    [InlineData("sepa_debit", "cus_guest", false)]
    [InlineData("card", "cus_other", false)]
    [InlineData("card", "cus_guest", true)]
    public async Task RecoveryCharge_RequiresTheBookingsSavedCardAndConfirmsOnlyTheOpenIntent(
        string type, string owner, bool eligible)
    {
        var h = new Harness();
        var id = await h.SeedBookingAsync(202m, b =>
        {
            b.StripeSetupIntentId = "seti_saved";
            b.StripeCustomerId = "cus_guest";
            b.StripePaymentMethodId = "pm_saved";
        });
        await h.LinkAsync(id);
        h.SetupCard(id, type, owner);
        await using var db = h.NewDb(new HostTenant(OrgA));
        var payment = await db.Payments.AsNoTracking().SingleAsync();
        var recovery = h.Recovery(db);
        var options = await recovery.OptionsAsync(id, payment.Id, default);
        Assert.Equal(eligible, options.Card != null);
        var request = new PaymentRecoveryRequest(202m, "EUR", null, Guid.NewGuid(), options.Card?.Reference);
        if (!eligible)
        {
            await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request, default));
            Assert.Equal(0, h.Confirmations);
            return;
        }

        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request with { Amount = 101m }, default));
        Assert.Equal("processing", (await recovery.ExecuteAsync(id, payment.Id, true, request, default)).Outcome);
        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, payment.Id, true, request, default));
        Assert.Equal(1, h.Confirmations);
        var manual = await Assert.ThrowsAsync<DomainConflictException>(() => h.RecordCashAsync(id, 202m, "concurrent-receipt"));
        Assert.Equal("payment_in_progress", manual.Code);
        Assert.Equal(PaymentStatus.Processing, (await db.Payments.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task RecoveryCharge_UsesScheduledChargeAtOrAfterTheAgreedDeadline(int deadlineOffset, bool due)
    {
        var h = new Harness();
        var row = DeferredRow("seti_saved", PaymentStatus.Pending, null);
        var id = await h.SeedBookingAsync(300m, b =>
        {
            AtItsDeadline(b);
            b.StripeSetupIntentId = "seti_saved";
            b.StripeCustomerId = "cus_guest";
            b.StripePaymentMethodId = "pm_saved";
            b.FreeRefundDeadline = new DateTime(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(deadlineOffset);
        }, row);
        h.SetupCard(id, "card", "cus_guest");
        await using var db = h.NewDb(new HostTenant(OrgA));
        var recovery = h.Recovery(db);
        var options = await recovery.OptionsAsync(id, row.Id, default);
        Assert.Equal(due, options.Card != null);
        var request = new PaymentRecoveryRequest(300m, "EUR", null, Guid.NewGuid(), options.Card?.Reference);
        if (!due)
        {
            await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, row.Id, true, request, default));
            return;
        }

        Assert.Equal("collected", (await recovery.ExecuteAsync(id, row.Id, true, request, default)).Outcome);
        await Assert.ThrowsAsync<DomainConflictException>(() => recovery.ExecuteAsync(id, row.Id, true, request, default));
        Assert.Equal("pi_deadline", (await db.Payments.AsNoTracking().SingleAsync()).StripePaymentIntentId);
    }

    private sealed class Harness
    {
        private readonly string _database = $"payment-link-{Guid.NewGuid():N}";
        private readonly Dictionary<string, PaymentIntent> _intents = new(StringComparer.Ordinal);
        private readonly Mock<IStripeService> _stripe = new();
        private readonly Guid _propertyId;
        private int _created;

        public Harness()
        {
            using var seed = NewDb(null);
            seed.Orgs.Add(new OrgEntity
            {
                Id = OrgA,
                Name = "Casa Org",
                Slug = "casa-org",
                StripeConnectedAccountId = Account,
                ConnectChargesEnabled = true,
            });
            var property = new Property
            {
                OrgId = OrgA,
                OwnerId = "auth0|owner-a",
                Name = "Casa del Lago",
                Address = "Via del Lago 1",
                City = "Como",
                MaxGuests = 4,
                Currency = "EUR",
            };
            seed.Properties.Add(property);
            seed.SaveChanges();
            _propertyId = property.Id;

            _stripe
                .Setup(s => s.CreateConnectedAccountPaymentIntentAsync(
                    It.IsAny<string>(),
                    It.IsAny<long>(),
                    It.IsAny<string>(),
                    It.IsAny<Dictionary<string, string>>(),
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, long amount, string currency, Dictionary<string, string> metadata, string _, string? _, CancellationToken _) =>
                {
                    var intent = new PaymentIntent
                    {
                        Id = $"pi_link_{++_created}",
                        ClientSecret = ClientSecretOf(amount),
                        Amount = amount,
                        Currency = currency,
                        Metadata = metadata,
                        Status = "requires_payment_method",
                    };
                    _intents[intent.Id] = intent;
                    LastIntentId = intent.Id;
                    return intent;
                });
            _stripe
                .Setup(s => s.GetPaymentIntentAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, string? _, CancellationToken _) => _intents[id]);
            _stripe
                .Setup(s => s.CancelPaymentIntentAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, string? _, string _, CancellationToken _) =>
                {
                    CancelledIntents.Add(id);
                    _intents[id].Status = "canceled";
                    return _intents[id];
                });
        }

        private readonly PaymentReminderTokens _tokens = new(new EphemeralDataProtectionProvider());
        public List<EmailContent> Reminders { get; } = [];
        public int Confirmations { get; private set; }

        public PaymentRecoveryService Recovery(AppDbContext db)
        {
            var emails = new Mock<IEmailQueue>();
            emails.Setup(x => x.Enqueue(It.IsAny<string>(), It.IsAny<EmailContent>(), "booking-payment-reminder"))
                .Returns((string _, EmailContent mail, string _) => { Reminders.Add(mail); return true; });
            var links = new PublicSiteLinks(Microsoft.Extensions.Options.Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://casazen.test" }));
            var config = new ConfigurationBuilder().Build();
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero));
            var deferred = new DeferredChargeService(db, _stripe.Object, null!, config, NullLogger<DeferredChargeService>.Instance, clock);
            return new PaymentRecoveryService(db, _stripe.Object, deferred, _tokens, links, emails.Object,
                config, NullLogger<PaymentRecoveryService>.Instance, clock);
        }

        public void SetupCard(Guid bookingId, string type, string customer, int? limit = null)
        {
            _stripe.Setup(x => x.ListCustomerPaymentIntentsAsync("cus_guest", Account, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<PaymentIntent>());
            _stripe.Setup(x => x.ChargePaymentMethodAsync(Account, "cus_guest", "pm_saved", 30000, "eur",
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PaymentIntent { Id = "pi_deadline", Amount = 30000, Currency = "eur", Status = "succeeded" });
            _stripe.Setup(x => x.GetSetupIntentAsync("seti_saved", Account, It.IsAny<CancellationToken>())).ReturnsAsync(new SetupIntent
            {
                Id = "seti_saved",
                Status = "succeeded",
                Usage = "off_session",
                CustomerId = "cus_guest",
                Metadata = limit == null ? new() { ["bookingId"] = bookingId.ToString() } : new()
                {
                    ["bookingId"] = bookingId.ToString(),
                    ["orgId"] = OrgA.ToString(),
                    ["kind"] = "direct-booking-onsite-guarantee",
                    ["consent"] = "onsite-balance-v1",
                    ["amount"] = (limit.Value * 100).ToString(),
                    ["currency"] = "EUR",
                },
                PaymentMethod = new Stripe.PaymentMethod
                {
                    Id = "pm_saved",
                    Type = type,
                    CustomerId = customer,
                    Card = new PaymentMethodCard { Brand = "visa", Last4 = "4242" }
                },
            });
            _stripe.Setup(x => x.SetIntentCustomerAsync(It.Is<string>(id => id == LastIntentId), Account, "cus_guest", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { _intents[LastIntentId].CustomerId = "cus_guest"; return _intents[LastIntentId]; });
            _stripe.Setup(x => x.ConfirmPaymentIntentOffSessionAsync(It.Is<string>(id => id == LastIntentId), Account, "pm_saved", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { Confirmations++; _intents[LastIntentId].Status = "succeeded"; return _intents[LastIntentId]; });
        }

        /// <summary>The PaymentIntent the last link made.</summary>
        public string LastIntentId { get; private set; } = string.Empty;

        public void AddIntent(PaymentIntent intent) => _intents.Add(intent.Id, intent);

        public List<string> CancelledIntents { get; } = [];

        public void SetIntentStatus(string intentId, string status) => _intents[intentId].Status = status;

        public async Task<ManualPaymentResult> RecordCashAsync(Guid bookingId, decimal amount, string key)
        {
            await using var db = NewDb(new HostTenant(OrgA));
            var service = new ManualPaymentService(
                db,
                Mock.Of<IFiscalRegimeService>(),
                NullLogger<ManualPaymentService>.Instance,
                new FixedTimeProvider(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero)),
                null,
                _stripe.Object);
            return await service.RecordAsync(
                new ManualPaymentCommand(bookingId, amount, Casazen.Core.Entities.PaymentMethod.CashOnArrival, null, null, key));
        }

        public string ClientSecretOf(long amountCents) => $"secret_for_{amountCents}";

        public AppDbContext NewDb(ITenantContext? tenant) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, tenant ?? NullTenantContext.Instance);

        public Task<Guid> SeedHostBookingAsync(decimal total) => SeedBookingAsync(total);

        /// <summary>A confirmed booking the host entered (with the arrangement of a link) unless <paramref name="configure"/> says otherwise, with its payments.</summary>
        public async Task<Guid> SeedBookingAsync(decimal total, Action<Booking>? configure = null, params Payment[] payments)
        {
            await using var db = NewDb(null);
            var guest = new Guest { OrgId = OrgA, FirstName = "Giulia", LastName = "Rossi", Email = $"{Guid.NewGuid():N}@example.com" };
            var booking = new Booking
            {
                OrgId = OrgA,
                PropertyId = _propertyId,
                GuestId = guest.Id,
                CheckInDate = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc),
                CheckOutDate = new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc),
                NumberOfGuests = 2,
                NumberOfAdults = 2,
                Status = BookingStatus.Confirmed,
                Source = BookingSource.Manual,
                HostPaymentArrangement = HostPaymentArrangement.PaymentLink,
                BasePrice = total,
                TotalPrice = total,
            };
            configure?.Invoke(booking);
            db.Guests.Add(guest);
            db.Bookings.Add(booking);
            foreach (var payment in payments)
            {
                payment.BookingId = booking.Id;
                db.Payments.Add(payment);
            }

            await db.SaveChangesAsync();
            return booking.Id;
        }

        public async Task<BookingPaymentLink> LinkAsync(Guid bookingId)
        {
            await using var db = NewDb(new HostTenant(OrgA));
            return await Service(db).CreateAsync(bookingId, CancellationToken.None);
        }

        public BookingPaymentLinkService Service(AppDbContext db)
        {
            var emails = new Mock<IEmailQueue>();
            emails.Setup(e => e.Enqueue(It.IsAny<string?>(), It.IsAny<EmailContent>(), It.IsAny<string>())).Returns(true);
            var links = new PublicSiteLinks(Microsoft.Extensions.Options.Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://casazen.test" }));
            return new BookingPaymentLinkService(
                db,
                _stripe.Object,
                emails.Object,
                links,
                NullLogger<BookingPaymentLinkService>.Instance,
                new FixedTimeProvider(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero)));
        }

        public CheckoutOutcomeService Outcomes()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_link" })
                .Build();
            return new CheckoutOutcomeService(
                NewDb(null),
                _stripe.Object,
                configuration,
                NullLogger<CheckoutOutcomeService>.Instance,
                new FixedTimeProvider(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero)), _tokens);
        }
    }

    private sealed class HostTenant(Guid orgId) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;

        public bool FilterEnabled => true;
    }
}
