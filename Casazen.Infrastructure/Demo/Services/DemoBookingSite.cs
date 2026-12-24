using System.Text.Json;
using System.Threading.Channels;
using Casazen.Core.Branding;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>Read-only demo scope once the test installation and its fixtures have been verified.</summary>
public sealed class DemoBookingSite
{
    private sealed record Target(Guid OrgId, HashSet<Guid> Properties, bool Sandbox, TouristTaxRate[] Rates, Dictionary<Guid, string> MapAddresses);
    private volatile Target? _target;

    internal Channel<Guid> Confirmations { get; } = Channel.CreateBounded<Guid>(128);

    internal void Enable(Guid orgId, IEnumerable<Guid> properties, bool sandbox = false, TouristTaxRate[]? rates = null,
        Dictionary<Guid, string>? mapAddresses = null) =>
        _target = new(orgId, [.. properties], sandbox, rates ?? [], mapAddresses ?? []);

    internal string? MapAddress(Guid orgId, Guid propertyId) =>
        _target is { } target && target.OrgId == orgId && target.Properties.Contains(propertyId)
            ? target.MapAddresses.GetValueOrDefault(propertyId) : null;

    // Only explicitly public demo fixtures. Never expose a host's private declarations on a public page.
    internal IEnumerable<TouristTaxRate> Rates(Guid orgId, TouristTaxComune comune) =>
        _target is { } target && target.OrgId == orgId ? target.Rates.Where(comune.Matches) : [];

    internal TouristTaxQuote WithFallback(Property property, TouristTaxStay stay, TouristTaxQuote original)
    {
        if (original.Status != TouristTaxQuoteStatus.RateUnavailable || !property.IsTestData ||
            !Includes(property.OrgId, property.Id)) return original;
        var rates = Rates(property.OrgId, TouristTaxComune.ForProperty(property)).ToArray();
        return rates.Length == 0 ? original : TouristTaxCalculator.Calculate(rates, stay);
    }

    internal static bool SandboxEnabled(IConfiguration config) =>
        config.GetValue<bool>("DemoSite:AllowSandbox") &&
        config["Stripe:PublishableKey"]?.StartsWith("pk_test_", StringComparison.Ordinal) == true &&
        (config["Stripe:SecretKey"]?.StartsWith("sk_test_", StringComparison.Ordinal) == true ||
         config["Stripe:SecretKey"]?.StartsWith("rk_test_", StringComparison.Ordinal) == true);

    internal static bool CleaningOnly(Routine routine) =>
        RoutineAction.TryParseList(routine.ActionsJson, out var actions)
        && actions is [{ Type: RoutineActionType.CreateCleaningRequest }];

    public bool Includes(Org org) => org.IsActive && _target is { } target &&
        target.OrgId == org.Id && (!org.CanTakeDirectPayments || target.Sandbox);

    public bool Includes(Guid orgId, Guid propertyId) =>
        _target is { } target && target.OrgId == orgId && target.Properties.Contains(propertyId);

    public static DirectBookingGuestInput SampleGuest { get; } = new("Ospite", "Demo", "ospite@example.com", null, "IT");

    public static bool IsSample(DirectBookingCreateInput input) =>
        input.PaymentOption == PaymentOption.OnSite && input.Guest.Email == SampleGuest.Email
        && !input.MarketingConsent && !input.MarketingConsentEmail && !input.MarketingConsentWhatsApp
        && input.Extras is not { Count: > 0 };
}

internal sealed record DemoSeason(Guid Id, string Istat, string City, decimal Amount, int MinimumAge, int MaxNights,
    string Start, string End, DateOnly From)
{
    internal TouristTaxRate AsRate() => new()
    {
        Id = Id,
        City = City,
        IstatCode = Istat,
        RatePerPersonPerNight = Amount,
        MinimumAge = MinimumAge,
        MaxNights = MaxNights,
        SeasonStart = Start,
        SeasonEnd = End,
        EffectiveFrom = From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        SourceAuthority = "demo",
        IsActive = true,
    };
}

internal sealed record DemoSiteConversation(Guid BookingId, OtaChannel Channel, string Question, string Reply, string FollowUp);

public sealed class DemoBookingSiteWorker(IServiceScopeFactory scopes, IConfiguration config,
    DemoBookingSite site, ILogger<DemoBookingSiteWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT_NAME") != "test" ||
            !Guid.TryParse(config["DemoSite:OrgId"], out var orgId) || orgId == Guid.Empty)
            return;

        List<Guid> existing;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var flags = services.GetRequiredService<IFeatureFlags>();
            if (!flags.IsEnabled(FeatureFlags.DemoBookingSite)) return;
            services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            var db = services.GetRequiredService<AppDbContext>();
            var schema = await db.Database.SqlQueryRaw<string>("select current_schema()::text as \"Value\"").SingleAsync(stoppingToken);
            if (schema != "casazen_test" || !await db.DemoEnvironmentSettings.AnyAsync(s => s.Enabled, stoppingToken))
                return;
            var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, stoppingToken);
            var sandbox = DemoBookingSite.SandboxEnabled(config);
            if (!org.IsActive || (org.CanTakeDirectPayments && !sandbox) ||
                !await db.Users.AnyAsync(u => u.OrgId == orgId && u.IsActive && u.Id.StartsWith("demo:"), stoppingToken))
                return;
            var properties = await db.Properties.Where(p => p.OrgId == orgId).ToListAsync(stoppingToken);
            if (properties.Count == 0 || properties.Any(p => !p.IsTestData)) return;

            var conversations = JsonSerializer.Deserialize<DemoSiteConversation[]>(config["DemoSite:Conversations"] ?? "[]") ?? [];
            var seed = (DemoEnvironmentService)services.GetRequiredService<IDemoEnvironmentService>();
            await seed.PrepareSiteAsync(orgId, properties, conversations, stoppingToken);
            // Replay only simulated confirmations. The event key is stable across restarts.
            existing = await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == orgId && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                    && (b.Guest.Email.EndsWith("@example.invalid") ||
                        (b.SpecialRequests == "TEST" && b.Guest.Email == DemoBookingSite.SampleGuest.Email)))
                .Select(b => b.Id).ToListAsync(stoppingToken);
            var seasons = JsonSerializer.Deserialize<DemoSeason[]>(config["DemoSite:Seasons"] ?? "[]") ?? [];
            // Only explicitly published listing addresses, never the private address of another property.
            var addresses = config.GetSection("DemoSite:MapAddresses").GetChildren()
                .Where(entry => Guid.TryParse(entry.Key, out _) && !string.IsNullOrWhiteSpace(entry.Value))
                .ToDictionary(entry => Guid.Parse(entry.Key), entry => entry.Value!.Trim());
            site.Enable(orgId, properties.Select(p => p.Id), sandbox, seasons.Select(s => s.AsRate()).ToArray(), addresses);
            try
            {
                // Complete only expressly simulated fixtures. Never create an approval or touch real documents.
                var leads = await db.StayGuests.Where(g => g.OrgId == orgId && g.Position == 0 &&
                    g.GuestId == g.Booking.GuestId && g.Booking.Guest.Email.EndsWith("@example.invalid") &&
                    g.Booking.Property.IsTestData && g.DocumentType == null && g.DocumentNumber == "" &&
                    db.BiometricVerificationLogs.Any(l => l.OrgId == orgId && l.BookingId == g.BookingId &&
                        l.GuestId == g.GuestId && l.ModelName == "demo-simulation" && l.Outcome == BiometricOutcome.Accept))
                    .ToListAsync(stoppingToken);
                foreach (var lead in leads)
                {
                    lead.DocumentType = GuestDocumentType.IdentityCard;
                    lead.DocumentNumber = $"TEST{lead.Id.ToString("N")[..5].ToUpperInvariant()}";
                    lead.DocumentIssuePlaceName = "Roma";
                    lead.DocumentIssuePlaceCode = "412058091";
                    lead.DocumentIssuedOn = new DateOnly(2024, 1, 1);
                    lead.DocumentExpiresOn = new DateOnly(2034, 1, 1);
                }

                var guides = JsonSerializer.Deserialize<Dictionary<Guid, GuestHouseGuide>>(config["DemoSite:Guides"] ?? "{}");
                var storage = services.GetRequiredService<GuestHouseGuideStorage>();
                foreach (var property in properties)
                {
                    if (property.GuestHouseGuideJson is null && guides is not null && guides.TryGetValue(property.Id, out var guide))
                        property.GuestHouseGuideJson = storage.Protect(property.Id, guide);
                }
                await db.SaveChangesAsync(stoppingToken);
                if (config["DemoSite:OldLogo"] is { Length: > 0 } old && old == org.LogoUrl &&
                    config["DemoSite:Logo"] is { Length: > 0 } logo)
                {
                    using var stream = new MemoryStream(Convert.FromBase64String(logo), writable: false);
                    await services.GetRequiredService<IOrgBrandingService>().SetImageAsync(orgId, BrandingImageKind.Logo, stream, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Demo guest content unavailable for {OrgId}", orgId);
            }
            logger.LogInformation("Test booking site ready for {OrgId}, {Count} test properties", orgId, properties.Count);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Test booking site disabled after provisioning failure for {OrgId}", orgId);
            return;
        }

        foreach (var id in existing)
            await PlanCleaningAsync(orgId, id, stoppingToken);

        await foreach (var id in site.Confirmations.Reader.ReadAllAsync(stoppingToken))
            await PlanCleaningAsync(orgId, id, stoppingToken);
    }

    private async Task PlanCleaningAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            var db = services.GetRequiredService<AppDbContext>();
            var propertyId = await (
                from b in db.Bookings
                join p in db.Properties on b.PropertyId equals p.Id
                join setup in db.PropertyCleaningSetups on p.Id equals setup.PropertyId
                join supplier in db.SupplierProfiles on setup.SupplierOrgId equals supplier.OrgId
                where b.Id == bookingId && b.OrgId == orgId && p.OrgId == orgId && p.IsTestData
                    && setup.OrgId == orgId && setup.Active && supplier.Email.EndsWith("@example.invalid")
                select p.Id).SingleOrDefaultAsync(ct);
            if (!site.Includes(orgId, propertyId)) return;

            await services.GetRequiredService<IRoutineService>().TriggerAsync(orgId, RoutineEventType.BookingConfirmed,
                $"demo-confirmed-{bookingId:N}", new { bookingId, propertyId }, DemoBookingSite.CleaningOnly, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to schedule test cleaning for {BookingId}", bookingId);
        }
    }
}

public partial class DemoEnvironmentService
{
    internal async Task PrepareSiteAsync(Guid orgId, List<Property> properties, DemoSiteConversation[] conversations, CancellationToken ct)
    {
        foreach (var p in properties)
            await FillDocumentsAsync(p, TestDataOrigins.Compliance, p.Id.ToString("N")[..8], ct);

        foreach (var chat in conversations)
        {
            var booking = await db.Bookings.AsNoTracking().Include(b => b.Guest)
                .SingleAsync(b => b.OrgId == orgId && b.Id == chat.BookingId, ct);
            if (!Enum.IsDefined(chat.Channel) || !properties.Any(p => p.Id == booking.PropertyId)
                || !booking.Guest.Email.EndsWith("@example.invalid", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A demo conversation requires a test guest and property.");

            var key = $"site-{booking.Id:N}";
            if (await db.OtaMessageThreads.AnyAsync(t => t.OrgId == orgId && t.OctorateThreadId == "TEST-" + key, ct))
                continue;
            var template = new DemoMessageThreadTemplate(key, DemoMessageThreadKind.OtaReservation,
                key, key, chat.Channel, booking.Guest.FirstName + " (TEST)",
                [new(true, 46, chat.Question, true), new(false, 34, chat.Reply), new(true, 7, chat.FollowUp)], "demo-site");
            await WriteThreadAsync(orgId, string.Empty, template, booking.PropertyId, booking.Id, ct);
        }
    }
}
