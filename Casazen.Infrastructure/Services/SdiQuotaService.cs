using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;

namespace Casazen.Infrastructure.Services;

public sealed record SdiQuota(DateOnly Period, int Sent, int Received, int Included, int TopUpCredits, int Remaining, int Excess,
    int TopUpCents, int TopUpSize, decimal PriceMonthly, bool IncludesVat, bool CanTopUp, bool Active);

public sealed class SdiQuotaService(AppDbContext db, IConfiguration config, IBillingEntryGate gate, PublicSiteLinks links, TimeProvider clock)
{
    internal const string MetadataKey = "sdiTopUp";
    private DateOnly Current => SdiSendUsage.PeriodOf(clock.GetUtcNow().UtcDateTime);
    private string? Price => CommercialPricing.Valid(config["Billing:Sdi:TopUpPriceId"]);

    public async Task<Dictionary<Guid, SdiQuota>> StaffAsync(Guid[] ids, DateOnly period, CancellationToken ct)
    {
        if (!SdiSendUsage.Enabled(config) || !db.Database.IsNpgsql()) return [];
        var orgs = await db.Orgs.AsNoTracking().Where(o => ids.Contains(o.Id) && o.HasPartitaIva).ToListAsync(ct);
        var hashes = orgs.Select(o => SdiSendUsage.VatHash(o.PartitaIvaNumber)).OfType<string>().Distinct().ToArray();
        var included = SdiSendUsage.IncludedMonthlySends(config);
        var balances = await SdiSendUsage.ReadManyAsync(db, hashes, period, included, ct);
        var result = new Dictionary<Guid, SdiQuota>();
        foreach (var org in orgs)
        {
            if (SdiSendUsage.VatHash(org.PartitaIvaNumber) is not { } hash) continue;
            var balance = balances.GetValueOrDefault(hash) ?? new SdiSendUsage.Month(period, 0, 0, included, 0);
            result.Add(org.Id, new(period, balance.Sent, balance.Received, included, balance.TopUpCredits, balance.Remaining, balance.Excess,
                SdiSendUsage.TopUpCents, SdiSendUsage.TopUpSize, SdiSendUsage.MonthlyPrice, config.GetValue<bool>("Billing:PricesIncludeVat"),
                false, FiscalAddonService.Active(org, config)));
        }
        return result;
    }

    public async Task<SdiQuota?> GetAsync(Guid id, OrgType type, CancellationToken ct)
    {
        if (!SdiSendUsage.Enabled(config)) return null;
        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.OrgType == type, ct);
        if (org == null) return null;
        var hash = org.HasPartitaIva ? SdiSendUsage.VatHash(org.PartitaIvaNumber) : null;
        var active = FiscalAddonService.Active(org, config);
        var period = Current;
        var included = SdiSendUsage.IncludedMonthlySends(config);
        var balance = hash != null && active
            ? await SdiSendUsage.ReadAsync(db, hash, period, included, ct)
            : new SdiSendUsage.Month(period, 0, 0, 0, 0);
        return new(period, balance.Sent, balance.Received, included, balance.TopUpCredits, balance.Remaining, balance.Excess,
            SdiSendUsage.TopUpCents, SdiSendUsage.TopUpSize, SdiSendUsage.MonthlyPrice, config.GetValue<bool>("Billing:PricesIncludeVat"),
            active && hash != null && Price != null && links.IsConfigured && !string.IsNullOrEmpty(org.StripeCustomerId), active);
    }

    public async Task<string> CheckoutAsync(Guid id, OrgType type, DateOnly period, Guid requestId, CancellationToken ct)
    {
        var quota = await GetAsync(id, type, ct);
        if (quota is not { CanTopUp: true } || period != quota.Period || requestId == Guid.Empty || Price is not { } price)
            throw AgencyUsagePricing.Unavailable();
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == id && o.OrgType == type, ct);
        if (string.IsNullOrWhiteSpace(org.StripeCustomerId) || !org.HasPartitaIva || SdiSendUsage.VatHash(org.PartitaIvaNumber) is not { } hash)
            throw AgencyUsagePricing.Unavailable();
        await gate.AssertCanChargeAsync(ct);
        var client = new StripeClient(config["Stripe:SecretKey"]);
        var item = await new PriceService(client).GetAsync(price, cancellationToken: ct);
        if (!item.Active || item.Currency != "eur" || item.UnitAmountDecimal != quota.TopUpCents || item.Type != "one_time" ||
            item.BillingScheme != "per_unit" || item.TaxBehavior != (quota.IncludesVat ? "inclusive" : "exclusive"))
            throw AgencyUsagePricing.Unavailable();
        var metadata = new Dictionary<string, string> { ["orgId"] = id.ToString(), [MetadataKey] = hash };
        var session = await new SessionService(client).CreateAsync(new SessionCreateOptions
        {
            Mode = "payment",
            Customer = org.StripeCustomerId,
            Metadata = metadata,
            PaymentIntentData = new() { Metadata = metadata },
            AutomaticTax = new() { Enabled = true },
            InvoiceCreation = new() { Enabled = true },
            CustomerUpdate = new() { Address = "auto", Name = "auto" },
            LineItems = [new() { Price = price, Quantity = 1 }],
            SuccessUrl = links.SdiTopUpReturn(type == OrgType.Supplier, true),
            CancelUrl = links.SdiTopUpReturn(type == OrgType.Supplier, false),
        }, new RequestOptions { IdempotencyKey = $"sdi-topup:{id:N}:{requestId:N}" }, ct);
        return session.Url ?? throw AgencyUsagePricing.Unavailable();
    }

    // Only the signed platform webhook calls this method. A late payment still belongs to the VAT at Checkout.
    internal static async Task<bool> CreditAsync(AppDbContext db, Session session, DateTime now, CancellationToken ct)
    {
        if (session.Mode != "payment" || session.PaymentStatus != "paid" || session.Currency != "eur" ||
            session.AmountSubtotal != SdiSendUsage.TopUpCents || session.AmountTotal is not >= SdiSendUsage.TopUpCents ||
            string.IsNullOrEmpty(session.Id) || string.IsNullOrEmpty(session.CustomerId) ||
            session.Metadata?.GetValueOrDefault(MetadataKey) is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
            !Guid.TryParse(session.Metadata.GetValueOrDefault("orgId"), out var id) ||
            !await db.Orgs.AsNoTracking().AnyAsync(o => o.Id == id && o.StripeCustomerId == session.CustomerId, ct))
            return false;
        return await SdiSendUsage.RecordAsync(db, id, hash, $"topup:{session.Id}", "topup", SdiSendUsage.TopUpSize, now, ct) == 1;
    }
}
