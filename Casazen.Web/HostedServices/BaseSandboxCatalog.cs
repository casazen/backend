using Casazen.Infrastructure.Services;
using Casazen.Web.Configuration;
using Stripe;
using Stripe.Checkout;

namespace Casazen.Web.HostedServices;

/// <summary>One-off preparation in the Railway test service. Never runs as part of a customer request.</summary>
public sealed class BaseSandboxCatalog(IConfiguration config, ILogger<BaseSandboxCatalog> logger) : BackgroundService
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["host"] = "Host Base",
        ["extra-home"] = "Host · immobile aggiuntivo",
        ["agency"] = "Agency Base · appartamento",
        ["ai"] = "AI operativa",
        ["ai-topup"] = "AI · 1 milione di token",
        ["sdi"] = "SdI · 50 fatture per partita IVA",
        ["sdi-topup"] = "SdI · 50 fatture aggiuntive",
    };

    public static bool Requested(IHostEnvironment environment, IConfiguration settings) =>
        environment.IsStaging() && settings["RAILWAY_ENVIRONMENT_NAME"] == "test" &&
        settings.GetValue<bool>("Billing:Base31:PrepareSandbox") &&
        settings["Stripe:SecretKey"] is { } key &&
        (key.StartsWith("sk_test_", StringComparison.Ordinal) || key.StartsWith("rk_test_", StringComparison.Ordinal));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var step = "account";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var client = await AgencyTestMeter.CasaZenSandboxAsync(config["Stripe:SecretKey"]);
            var prices = new PriceService(client);
            var ids = new Dictionary<string, string>();
            foreach (var (code, name) in Names)
            {
                step = code;
                var cents = checked((long)(Base31Offer.Monthly(code) * 100));
                var lookup = $"casazen_base_{code.Replace('-', '_')}_eur_{cents}_exclusive";
                var once = code.EndsWith("-topup", StringComparison.Ordinal);
                var list = await prices.ListAsync(new PriceListOptions { LookupKeys = [lookup] }, cancellationToken: ct);
                var price = list.Data.SingleOrDefault() ?? await prices.CreateAsync(new PriceCreateOptions
                {
                    Currency = "eur",
                    UnitAmount = cents,
                    TaxBehavior = "exclusive",
                    LookupKey = lookup,
                    ProductData = new() { Name = $"CasaZen TEST · {name}" },
                    Recurring = once ? null : new() { Interval = "month", UsageType = "licensed" },
                }, new RequestOptions { IdempotencyKey = lookup }, ct);
                if (price.Livemode || !price.Active || price.LookupKey != lookup || price.Currency != "eur" ||
                    price.TaxBehavior != "exclusive" || price.UnitAmountDecimal != cents || price.BillingScheme != "per_unit" ||
                    price.TransformQuantity != null || price.CustomUnitAmount != null ||
                    (once ? price.Type != "one_time" || price.Recurring != null :
                        price.Type != "recurring" || price.Recurring is not { Interval: "month", IntervalCount: 1, UsageType: "licensed" }))
                    throw new InvalidOperationException();
                ids.Add(code, price.Id);
                logger.LogInformation("CasaZen sandbox price {Code} {PriceId}", code, price.Id);
            }

            var sessions = new SessionService(client);
            step = "checkout-host";
            await CheckAsync("subscription", 2900, [("host", 1), ("extra-home", 2), ("ai", 1)]);
            step = "checkout-agency";
            await CheckAsync("subscription", 35000, [("agency", 25)]);
            step = "checkout-issuer";
            await CheckAsync("subscription", 1690, [("sdi", 1)]);
            step = "checkout-credit";
            await CheckAsync("payment", 1590, [("sdi-topup", 1), ("ai-topup", 1)]);
            logger.LogInformation("CasaZen sandbox validated seven prices and expired four test checkouts");

            async Task CheckAsync(string mode, long amount, (string Code, long Quantity)[] lines)
            {
                var session = await sessions.CreateAsync(new SessionCreateOptions
                {
                    Mode = mode,
                    SuccessUrl = "https://example.invalid/success",
                    CancelUrl = "https://example.invalid/cancel",
                    ExpiresAt = DateTime.UtcNow.AddMinutes(40),
                    LineItems = lines.Select(l => new SessionLineItemOptions { Price = ids[l.Code], Quantity = l.Quantity }).ToList(),
                }, cancellationToken: ct);
                if (session.Livemode) throw new InvalidOperationException();
                var closed = await sessions.ExpireAsync(session.Id, cancellationToken: ct);
                if (closed.Status != "expired" || session.AmountSubtotal != amount || session.Currency != "eur" ||
                    session.Mode != mode || session.PaymentStatus != "unpaid") throw new InvalidOperationException();
            }
        }
        catch (Exception ex)
        {
            // Do not log request payloads, keys or session URLs.
            logger.LogError("CasaZen sandbox validation stopped at {Step} ({Reason})", step,
                ex is StripeException stripe ? stripe.StripeError?.Code ?? stripe.HttpStatusCode.ToString() : ex.GetType().Name);
        }
    }
}
