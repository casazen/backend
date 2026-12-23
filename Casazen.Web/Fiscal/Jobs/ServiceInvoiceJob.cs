using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Payments;
using Casazen.Infrastructure.GuestPortal;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Stripe;

namespace Casazen.Web.BackgroundJobs;

/// <summary>Invoice new captures on the seller's account. PlatformCommissionClosing invoices the retained fees monthly.
/// Payment is already settled by the platform charge. Neither invoice is allowed to collect again.</summary>
public sealed class ServiceInvoiceJob(AppDbContext db, TimeProvider clock, ILogger<ServiceInvoiceJob> logger,
    SellerElectronicInvoices electronic, IStripeClient? client = null, IHostEnvironment? environment = null, IConfiguration? configuration = null)
{
    private IStripeClient Client => client ?? StripeConfiguration.StripeClient;

    [DisableConcurrentExecution(JobLockTimeouts.FrequentSeconds)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        await ProcessGuestOrdersAsync(ct);
        if (environment is not null && !environment.IsProduction() &&
            StripeKeyModes.Of(configuration?["Stripe:SecretKey"]) != StripeKeyMode.Test) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var ids = await db.ServiceRequestPayments.AsNoTracking()
            .Where(p => p.BillingJson != null && p.BillingNextAttemptAt <= now &&
                ((p.FundsModel == ServiceFundsModel.PlatformHeld && p.CapturedAt != null) ||
                 (p.FundsModel == ServiceFundsModel.DirectCharge && p.PaidVia == ServicePaymentChannel.Stripe && p.PaidAt != null)))
            .OrderBy(p => p.BillingNextAttemptAt).Select(p => p.Id).Take(100).ToListAsync(ct);
        foreach (var id in ids)
        {
            // System job. The account and recipient are derived from the captured payment only.
            var p = await db.ServiceRequestPayments.Where(p => p.Id == id).IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .Include(x => x.SupplierOrg).Include(x => x.PayerOrg)
                .Include(x => x.ServiceRequest).ThenInclude(r => r.Customer)
                .SingleAsync(ct);
            var refunds = await db.ServiceRequestPaymentRefunds.AsNoTracking()
                .Where(r => r.ServiceRequestPaymentId == id && r.Status == ServicePaymentRefundStatus.Succeeded)
                .OrderBy(r => r.Sequence).ToListAsync(ct);
            await ProcessAsync(p, refunds, null, Client, now, ct);
            db.ChangeTracker.Clear();
        }
    }

    private async Task ProcessGuestOrdersAsync(CancellationToken ct)
    {
        if (configuration == null || !GuestSupplierCheckout.Enabled(configuration)) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var key = configuration[$"{GuestSupplierCheckout.ActiveSection(configuration)}:SecretKey"];
        IStripeClient guestClient = client != null && client.ApiKey == key ? client : new StripeClient(key);
        var orders = GuestSupplierCheckout.ForMode(db.GuestSupplierOrders, configuration)
            .Where(x => x.CustomerBillingJson != null && x.StripePaymentIntentId != null &&
                (x.State == GuestSupplierOrderState.Accepted || x.State == GuestSupplierOrderState.Completed ||
                 x.State == GuestSupplierOrderState.Disputed || x.State == GuestSupplierOrderState.Resolved ||
                 x.State == GuestSupplierOrderState.Released) && x.BillingNextAttemptAt <= now);
        var ids = await orders.AsNoTracking().OrderBy(x => x.BillingNextAttemptAt)
            .Select(x => x.Id).Take(100).ToListAsync(ct);
        foreach (var id in ids)
        {
            var order = await orders.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (order == null) continue;
            try
            {
                var seller = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == order.SupplierOrgId, ct);
                var p = GuestOrderBilling.ForInvoice(order, seller);
                var refunds = new List<ServiceRequestPaymentRefund>();
                if (order.RefundStatus == "succeeded" && order.RefundCents > 0 && order.StripeRefundAttempt is Guid refund)
                    refunds.Add(new() { Id = refund, AmountCents = order.RefundCents });
                await ProcessAsync(p, refunds, order, guestClient, now, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                logger.LogInformation("Guest order {OrderId} changed during invoicing, retrying on next run", id);
            }
            finally { db.ChangeTracker.Clear(); }
        }
    }

    private async Task ProcessAsync(ServiceRequestPayment p, List<ServiceRequestPaymentRefund> refunds,
        GuestSupplierOrder? guest, IStripeClient stripe, DateTime now, CancellationToken ct)
    {
        var id = p.Id;
        var state = ServiceBilling.Read(p.BillingJson) ?? new ServiceBilling();
        async Task Save()
        {
            p.BillingJson = JsonSerializer.Serialize(state);
            if (guest != null) guest.BillingJson = p.BillingJson;
            await db.SaveChangesAsync(ct);
        }

        async Task EnqueueAsync(SellerDocument document)
        {
            // A test checkout can issue Stripe test documents, never a delegated fiscal submission.
            if (guest?.StripeSandbox == true)
            {
                if (state.Documents.All(d => d.Id != document.Id)) state.Documents.Add(document);
                return;
            }
            await electronic.EnqueueAsync(p, state, document, ct);
        }

        state.RequiresAttention = false;

        async Task Attempt(string document, Func<Task> issue)
        {
            try
            {
                if (p.ServiceRequest.SupplierOrgId != p.SupplierOrgId)
                    throw new InvalidOperationException("Inconsistent seller.");
                await issue();
            }
            catch (Exception ex) when (ex is StripeException or InvalidOperationException)
            {
                state.RequiresAttention = true;
                logger.LogWarning("Service payment {PaymentId} {Document} needs attention ({Code})", id, document,
                    (ex as StripeException)?.StripeError?.Code ?? ex.GetType().Name);
            }
        }

        await Attempt("sale", async () =>
        {
            var request = p.ServiceRequest;
            var validBuyer = p.PayerKind switch
            {
                ServicePayerKind.Host => request.RentalContext != ServiceRequestRentalContext.Showcase
                    && p.PayerOrgId == request.OrgId && p.PayerOrg is not null && request.OrgId != p.SupplierOrgId,
                ServicePayerKind.Private => request.RentalContext == ServiceRequestRentalContext.Showcase
                    && p.PayerOrgId is null && request.OrgId == p.SupplierOrgId
                    && (guest != null ? request.CustomerBilling != null
                            : request.Customer is { AnonymizedAt: null } buyer && buyer.OrgId == p.SupplierOrgId),
                _ => false,
            };
            if (!validBuyer && !state.Sale.Sent)
                throw new InvalidOperationException("Inconsistent service recipient.");

            var account = state.Sale.Account ?? (p.FundsModel == ServiceFundsModel.DirectCharge
                ? p.ConnectedAccountId : p.SupplierOrg.StripeConnectedAccountId);
            if (string.IsNullOrWhiteSpace(account))
                throw new InvalidOperationException("Seller account missing.");
            // The monthly platform invoice bills the guarantee to the host. Preserve the basis of existing seller invoices.
            state.SellerExcludesGuarantee ??= p.Guaranteed && p.CommissionAddedToPrice && p.PayerOrgId != null
                && state.Sale.Invoice == null && state.Sale.Number == null && !state.Sale.Sent;
            var sellerAmount = state.SellerExcludesGuarantee == true ? p.NetCents : p.AmountCents;
            state.Sale.Account = account;
            await Save();
            // A failed courtesy email must never prevent statutory processing.
            await Attempt("sale_issue", () => IssueAsync(stripe, p, state.Sale, sellerAmount, Save, ct));
            if (state.Sale.IssuedAt is { } issuedAt)
            {
                await EnqueueAsync(new SellerDocument
                {
                    Id = p.Id,
                    Number = state.Sale.Number,
                    IssuedAt = issuedAt,
                    AmountCents = sellerAmount,
                    VatCents = state.Sale.VatCents,
                });
                await Save();
            }
            if (state.Sale.Number == null) return;
            var remaining = sellerAmount;
            foreach (var refund in refunds)
            {
                var creditAmount = Math.Min(remaining, refund.AmountCents);
                remaining -= creditAmount;
                if (creditAmount <= 0 || state.Credits.ContainsKey(refund.Id)) continue;
                var credit = await new CreditNoteService(stripe).CreateAsync(new CreditNoteCreateOptions
                {
                    Invoice = state.Sale.Invoice,
                    Amount = creditAmount,
                    // The actual refund has already succeeded on the platform.
                    OutOfBandAmount = creditAmount,
                    Metadata = new() { ["serviceRefund"] = refund.Id.ToString() },
                }, new RequestOptions { StripeAccount = account, IdempotencyKey = $"service-credit-{refund.Id:N}" }, ct);
                await EnqueueAsync(new SellerDocument
                {
                    Id = refund.Id,
                    Kind = "credit",
                    Number = credit.Number,
                    AmountCents = creditAmount,
                    VatCents = credit.TotalTaxes?.Sum(t => t.Amount) ?? 0,
                    IssuedAt = credit.Created == default ? now : credit.Created,
                });
                state.Credits[refund.Id] = credit.Id;
                await Save();
            }
        });

        foreach (var doc in state.Documents)
            await Attempt("electronic", () => electronic.AdvanceAsync(p, state, doc, Save, ct));

        var retryBilling = state.RequiresAttention;
        state.RequiresAttention |= state.Documents.Any(d => d.Status is "rejected" or "blocked" || d.ErrorCode != null);
        p.BillingNextAttemptAt = retryBilling ? now.AddMinutes(30)
            : state.Documents.Any(d => d.Status is "pending" or "submitted"
                || (d.Status == "delivered" && SellerElectronicInvoices.NeedsPreservation(d))) ? now.AddMinutes(5)
            : p.FundsModel == ServiceFundsModel.DirectCharge || p.ReleasedAt != null || p.RefundedCents == p.AmountCents ? null : now.AddMinutes(15);
        if (guest != null)
            guest.BillingNextAttemptAt = p.BillingNextAttemptAt;
        await Save();
    }

    private async Task IssueAsync(IStripeClient stripe, ServiceRequestPayment p, ServiceBilling.InvoiceProgress progress,
        int amount, Func<Task> save, CancellationToken ct)
    {
        if (progress.Sent)
            return;
        const string kind = "service";
        RequestOptions Step(string step) => new()
        {
            StripeAccount = progress.Account,
            IdempotencyKey = $"cz-{kind}-{p.Id:N}-{step}",
        };
        var metadata = new Dictionary<string, string> { ["kind"] = kind, ["servicePaymentId"] = p.Id.ToString() };

        if (progress.Customer is null)
        {
            var org = p.PayerOrg;
            var customer = org == null ? p.ServiceRequest.Customer : null;
            var billing = org == null ? p.ServiceRequest.CustomerBilling : null;
            var email = org?.ContactEmail ?? billing?.Email ?? customer?.Email;
            var profile = org is null ? null : await db.OrgFiscalIssuerProfiles.AsNoTracking()
                .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .SingleOrDefaultAsync(x => x.OrgId == org.Id && x.PropertyOwnerId == null, ct);
            var name = profile?.LegalName ?? org?.LegalName ?? org?.Name ?? billing?.FullName ?? customer?.FullName;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email))
                throw new InvalidOperationException("Missing recipient.");
            var address = new AddressOptions
            {
                Country = profile?.CountryCode ?? org?.BillingCountry,
                City = profile?.City,
                Line1 = profile?.AddressStreet,
                Line2 = profile?.AddressCivic,
                PostalCode = profile?.PostalCode,
            };
            if (billing != null)
                address = new AddressOptions
                {
                    Country = billing.CountryCode,
                    City = billing.City,
                    Line1 = billing.Address,
                    PostalCode = billing.PostalCode,
                    State = billing.Province
                };
            if (string.IsNullOrWhiteSpace(address.Country) && p.StripeChargeId is not null)
            {
                var charge = await new ChargeService(stripe).GetAsync(p.StripeChargeId,
                    requestOptions: p.FundsModel == ServiceFundsModel.DirectCharge ? Step("charge") : null, cancellationToken: ct);
                var a = charge.BillingDetails?.Address;
                address = new AddressOptions { Country = a?.Country, City = a?.City, Line1 = a?.Line1, Line2 = a?.Line2, PostalCode = a?.PostalCode };
            }
            if (string.IsNullOrWhiteSpace(address.Country))
                throw new InvalidOperationException("Missing tax location.");
            var recipient = new CustomerCreateOptions { Name = name, Email = email, Address = address, Metadata = metadata };
            var vat = profile?.VatNumber ?? org?.VatId ?? org?.PartitaIvaNumber;
            if (!string.IsNullOrWhiteSpace(vat) && address.Country == "IT")
                recipient.TaxIdData = [new() { Type = "eu_vat", Value = vat.StartsWith("IT", StringComparison.OrdinalIgnoreCase) ? vat : $"IT{vat}" }];
            progress.Customer = (await new CustomerService(stripe).CreateAsync(recipient, Step("recipient"), ct)).Id;
            await save();
        }

        var invoices = new InvoiceService(stripe);
        if (progress.Invoice is null)
        {
            var draft = await invoices.CreateAsync(new InvoiceCreateOptions
            {
                Customer = progress.Customer,
                Currency = p.Currency.ToLowerInvariant(),
                CollectionMethod = "send_invoice",
                DaysUntilDue = 1,
                AutoAdvance = false,
                PendingInvoiceItemsBehavior = "exclude",
                AutomaticTax = new() { Enabled = true },
                Metadata = metadata,
            }, Step("draft"), ct);
            progress.Invoice = draft.Id;
            await save();
        }

        var invoice = await invoices.GetAsync(progress.Invoice, null, Step("read"), ct);
        if (invoice.Status == "draft" && invoice.Lines.Data.Count == 0)
        {
            await new InvoiceItemService(stripe).CreateAsync(new InvoiceItemCreateOptions
            {
                Customer = progress.Customer,
                Invoice = progress.Invoice,
                Currency = p.Currency.ToLowerInvariant(),
                Amount = amount,
                TaxBehavior = "inclusive",
                Discountable = false,
                Metadata = metadata,
                Description = p.ServiceRequest.ServiceNameSnapshot ?? p.ServiceRequest.Category,
            }, Step("line"), ct);
            invoice = await invoices.GetAsync(progress.Invoice, null, Step("read"), ct);
        }
        if (invoice.Id != progress.Invoice || !string.Equals(invoice.Currency, p.Currency, StringComparison.OrdinalIgnoreCase)
            || invoice.Total != amount || invoice.CustomerId != progress.Customer || invoice.Lines.Data.Count != 1
            || invoice.AutomaticTax?.Status != "complete" || invoice.StartingBalance != 0)
            throw new InvalidOperationException("Invoice needs review.");
        if (invoice.Status == "draft")
            invoice = await invoices.FinalizeInvoiceAsync(progress.Invoice, new() { AutoAdvance = false }, Step("final"), ct);
        if (invoice.Status == "open" && invoice.AmountRemaining == amount)
            invoice = await invoices.PayAsync(progress.Invoice, new() { PaidOutOfBand = true }, Step("settle"), ct);
        if (invoice.Status != "paid" || invoice.Total != amount || string.IsNullOrWhiteSpace(invoice.Number))
            throw new InvalidOperationException("Invoice settlement requires review.");
        progress.Number = invoice.Number;
        progress.IssuedAt ??= invoice.StatusTransitions?.FinalizedAt ?? clock.GetUtcNow().UtcDateTime;
        progress.VatCents = invoice.TotalTaxes?.Sum(t => t.Amount) ?? 0;
        await save();
        await invoices.SendInvoiceAsync(progress.Invoice, null, Step("send"), ct);
        progress.Sent = true;
    }
}
