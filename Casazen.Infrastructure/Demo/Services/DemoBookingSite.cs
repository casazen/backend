using Casazen.Core.Entities;
using System.Text.Json;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>Read-only demo scope once the test installation and its fixtures have been verified.</summary>
public sealed class DemoBookingSite
{
    private sealed record Target(Guid OrgId, HashSet<Guid> Properties);
    private volatile Target? _target;

    internal void Enable(Guid orgId, IEnumerable<Guid> properties) => _target = new(orgId, [.. properties]);

    public bool Includes(Org org) => org.IsActive && !org.CanTakeDirectPayments && _target?.OrgId == org.Id;

    public bool Includes(Guid orgId, Guid propertyId) =>
        _target is { } target && target.OrgId == orgId && target.Properties.Contains(propertyId);

    public static DirectBookingGuestInput SampleGuest { get; } = new("Ospite", "Demo", "ospite@example.com", null, "IT");

    public static bool IsSample(DirectBookingCreateInput input) =>
        input.PaymentOption == PaymentOption.OnSite && input.Guest.Email == SampleGuest.Email
        && !input.MarketingConsent && !input.MarketingConsentEmail && !input.MarketingConsentWhatsApp
        && input.Extras is not { Count: > 0 };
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
            if (!org.IsActive || org.CanTakeDirectPayments ||
                !await db.Users.AnyAsync(u => u.OrgId == orgId && u.IsActive && u.Id.StartsWith("demo:"), stoppingToken))
                return;
            var properties = await db.Properties.Where(p => p.OrgId == orgId).ToListAsync(stoppingToken);
            if (properties.Count == 0 || properties.Any(p => !p.IsTestData)) return;

            var conversations = JsonSerializer.Deserialize<DemoSiteConversation[]>(config["DemoSite:Conversations"] ?? "[]") ?? [];
            var seed = (DemoEnvironmentService)services.GetRequiredService<IDemoEnvironmentService>();
            await seed.PrepareSiteAsync(orgId, properties, conversations, stoppingToken);
            site.Enable(orgId, properties.Select(p => p.Id));
            logger.LogInformation("Test booking site ready for {OrgId}, {Count} test properties", orgId, properties.Count);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Test booking site disabled after provisioning failure for {OrgId}", orgId);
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
