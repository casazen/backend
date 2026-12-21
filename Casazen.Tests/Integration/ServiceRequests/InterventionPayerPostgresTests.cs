using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.ServiceRequests;

public sealed class InterventionPayerFactory : CasazenWebApplicationFactory
{
    internal InterventionNotificationRecorder Notifications { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:InterventionPayer"] = "true" }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton<IEmailQueue>(Notifications);
            services.RemoveAll<IPushNotificationService>();
            services.AddSingleton<IPushNotificationService>(Notifications);
        });
    }
}

internal sealed class InterventionNotificationRecorder : IEmailQueue, IPushNotificationService
{
    private readonly object _gate = new();
    private readonly List<(string? To, string Template)> _emails = [];
    private readonly List<(string Key, PushAudience Audience, PushNotificationPayload Payload)> _pushes = [];

    public IReadOnlyList<(string? To, string Template)> Emails
    {
        get
        {
            lock (_gate)
                return [.. _emails];
        }
    }

    public IReadOnlyList<(string Key, PushAudience Audience, PushNotificationPayload Payload)> Pushes
    {
        get
        {
            lock (_gate)
                return [.. _pushes];
        }
    }

    public bool Enqueue(string? to, EmailContent content, string template)
    {
        lock (_gate)
            _emails.Add((to, template));
        return true;
    }

    public bool Enqueue(string deliveryKey, PushAudience audience, PushNotificationPayload payload)
    {
        lock (_gate)
            _pushes.Add((deliveryKey, audience, payload));
        return true;
    }
}

public class InterventionPayerPostgresTests(InterventionPayerFactory factory, CasazenWebApplicationFactory flagOff)
    : IClassFixture<InterventionPayerFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresFact]
    public async Task SetPayer_Owner_IsRefusedWithoutAnOwner_AndSavedOnceThePropertyHasOne()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        using var host = factory.Host(world);

        var refused = await host.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer = "Owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains(ServiceRequestInterventionErrors.PayerOwnerMissing, await refused.Content.ReadAsStringAsync());

        await SeedOwnerAsync(world);
        var response = await host.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer = "Owner" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.Equal("Owner", JsonSerializer.Deserialize<JsonElement>(text).GetProperty("payer").GetString());
        Assert.Equal(ServiceRequestPayer.Owner, (await factory.LoadRequestAsync(id)).Payer);
    }

    [PostgresTheory]
    [InlineData("Guest")]
    [InlineData("Tenant")]
    public async Task CreateAndSetPayer_AnyPayerButAgencyOrOwner_IsAValidationError(string payer)
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        using var host = factory.Host(world);

        var created = await host.PostAsJsonAsync("/api/service-requests", Body(world, payer, world.BookingId));
        var changed = await host.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer });

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Contains("validation_error", await created.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        Assert.Contains("validation_error", await changed.Content.ReadAsStringAsync());
        Assert.Equal(ServiceRequestPayer.Agency, (await factory.LoadRequestAsync(id)).Payer);
    }

    [PostgresFact]
    public async Task Migration_TurnsAGuestPayerOfAnExistingRequestIntoTheAgency()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ServiceRequests\" SET \"Payer\" = 2 WHERE \"Id\" = {id}");
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync("20261221092320_AddOrgDefaultLateArrival");
        await migrator.MigrateAsync();

        Assert.Equal(ServiceRequestPayer.Agency, (await factory.LoadRequestAsync(id)).Payer);
    }

    [PostgresFact]
    public async Task SetPayer_OnACompletedRequest_IsLocked()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        await factory.ChangeRequestAsync(id, r =>
        {
            r.Status = ServiceRequestStatus.Completato;
            r.CompletedAt = DateTime.UtcNow;
        });
        using var host = factory.Host(world);

        var response = await host.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer = "Owner" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(ServiceRequestInterventionErrors.PayerLocked, await response.Content.ReadAsStringAsync());
        Assert.Equal(ServiceRequestPayer.Agency, (await factory.LoadRequestAsync(id)).Payer);
    }

    [PostgresFact]
    public async Task SetPayerAndReassign_ByAHostOfAnotherOrg_AreNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var other = await SeedSupplierAsync(world, trusted: true);
        var strangerId = $"auth0|payer-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, "PropertyOwner");

        var payer = await stranger.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer = "Owner" });
        var reassign = await stranger.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = other.OrgId });

        Assert.Equal(HttpStatusCode.NotFound, payer.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, reassign.StatusCode);
        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(ServiceRequestPayer.Agency, stored.Payer);
        Assert.Equal(world.SupplierOrgId, stored.SupplierOrgId);
    }

    [PostgresFact]
    public async Task Reassign_ANewRequest_MovesItToTheOtherSupplier_AndThePreviousOneNoLongerSeesIt()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var other = await SeedSupplierAsync(world, trusted: true);
        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = other.OrgId });
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var dto = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(other.OrgId, dto.GetProperty("supplierOrgId").GetGuid());
        Assert.Equal("Richiesto", dto.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, dto.GetProperty("reassignedAt").ValueKind);

        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(other.OrgId, stored.SupplierOrgId);
        Assert.Equal(world.SupplierOrgId, stored.PreviousSupplierOrgId);
        Assert.Equal(world.HostUserId, stored.ReassignedByUserId);
        Assert.NotNull(stored.ReassignedAt);
        Assert.Null(stored.ServiceListingId);
        Assert.Null(stored.EstimatedAmountCents);

        using var previous = factory.Supplier(world);
        Assert.Equal(HttpStatusCode.NotFound, (await previous.GetAsync($"/api/service-requests/{id}")).StatusCode);
        using var next = factory.CreateAuthenticatedClient(other.UserId, "Supplier");
        var seen = await next.GetAsync($"/api/service-requests/{id}");
        Assert.True(seen.StatusCode == HttpStatusCode.OK, await seen.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, (await seen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("payer").ValueKind);
    }

    [PostgresFact]
    public async Task Reassign_TellsThePreviousSupplier_ByEmailAndPush()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var other = await SeedSupplierAsync(world, trusted: true);
        var previousEmail = await SupplierEmailAsync(world.SupplierOrgId);
        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = other.OrgId });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        Assert.Contains(factory.Notifications.Emails, e => e.To == previousEmail && e.Template == EmailTemplates.Names.ServiceRequestReassignedAway);
        var push = Assert.Single(factory.Notifications.Pushes, p => p.Payload.Type == PushTypes.ServiceRequestReassignedAway && p.Payload.ServiceRequestId == id);
        Assert.Equal(PushAudience.SupplierOrg(world.SupplierOrgId), push.Audience);
        Assert.DoesNotContain(factory.Notifications.Emails, e => e.To != previousEmail && e.Template == EmailTemplates.Names.ServiceRequestReassignedAway);
        Assert.Contains(factory.Notifications.Pushes, p => p.Payload.Type == PushTypes.ServiceRequestCreated && p.Audience == PushAudience.SupplierOrg(other.OrgId));
    }

    [PostgresFact]
    public async Task Reassign_PreviousSupplierWithNewRequestsOff_IsNotTold()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var other = await SeedSupplierAsync(world, trusted: true);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var settings = db.SupplierSettings.SingleOrDefault(s => s.OrgId == world.SupplierOrgId);
            if (settings is null)
            {
                settings = new SupplierSettings { OrgId = world.SupplierOrgId };
                db.SupplierSettings.Add(settings);
            }

            settings.NotifyNewRequests = false;
            await db.SaveChangesAsync();
        }

        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = other.OrgId });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        Assert.DoesNotContain(factory.Notifications.Pushes, p => p.Payload.Type == PushTypes.ServiceRequestReassignedAway && p.Payload.ServiceRequestId == id);
    }

    [PostgresFact]
    public async Task Reassign_ToASupplierTheHostCannotReach_IsSupplierNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var unknown = await SeedSupplierAsync(world, trusted: false);
        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = unknown.OrgId });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ServiceRequestErrorCodes.SupplierNotFound, await response.Content.ReadAsStringAsync());
        Assert.Equal(world.SupplierOrgId, (await factory.LoadRequestAsync(id)).SupplierOrgId);
    }

    [PostgresFact]
    public async Task Reassign_ATakenRequestOrToTheSameSupplier_IsRefused()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        var other = await SeedSupplierAsync(world, trusted: true);
        using var host = factory.Host(world);

        var same = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = world.SupplierOrgId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, same.StatusCode);
        Assert.Contains(ServiceRequestInterventionErrors.ReassignSameSupplier, await same.Content.ReadAsStringAsync());

        await factory.ChangeRequestAsync(id, r =>
        {
            r.Status = ServiceRequestStatus.PresoInCarico;
            r.TakenAt = DateTime.UtcNow;
        });
        var taken = await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = other.OrgId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, taken.StatusCode);
        Assert.Contains(ServiceRequestInterventionErrors.ReassignNotAllowed, await taken.Content.ReadAsStringAsync());
        Assert.Equal(world.SupplierOrgId, (await factory.LoadRequestAsync(id)).SupplierOrgId);
    }

    [PostgresFact]
    public async Task FlagOff_TheEndpointsAreNotFound_AndThePayerOfANewRequestIsTheAgency()
    {
        var world = await ServiceRequestWorlds.SeedAsync(flagOff);
        var id = await flagOff.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        using var host = flagOff.Host(world);

        Assert.Equal(HttpStatusCode.NotFound, (await host.PatchAsJsonAsync($"/api/service-requests/{id}/payer", new { payer = "Owner" })).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.PostAsJsonAsync($"/api/service-requests/{id}/reassign", new { supplierOrgId = Guid.NewGuid() })).StatusCode);

        var created = await host.PostAsJsonAsync("/api/service-requests", Body(world, "Owner", world.BookingId));
        var text = await created.Content.ReadAsStringAsync();
        Assert.True(created.StatusCode == HttpStatusCode.Created, text);
        var createdId = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("id").GetGuid();
        Assert.Equal(ServiceRequestPayer.Agency, (await flagOff.LoadRequestAsync(createdId)).Payer);
    }

    private static object Body(ServiceRequestWorld world, string payer, Guid? bookingId) => new
    {
        propertyId = world.PropertyId,
        bookingId,
        supplierOrgId = world.SupplierOrgId,
        category = "cleaning",
        notes = "Pulizia straordinaria TEST",
        serviceListingId = world.ListingId,
        scheduledStartUtc = ServiceRequestWorlds.Slot(hour: 15, day: DayOfWeek.Thursday),
        payer,
    };

    private async Task SeedOwnerAsync(ServiceRequestWorld world)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = new PropertyOwner { OrgId = world.HostOrgId, FirstName = "Test", LastName = "Proprietario", Email = $"owner-{Guid.NewGuid():N}@example.com" };
        db.PropertyOwners.Add(owner);
        db.PropertyOwnerships.Add(new PropertyOwnership
        {
            OrgId = world.HostOrgId,
            PropertyId = world.PropertyId,
            PropertyOwnerId = owner.Id,
            SharePercent = 100m,
            OwnershipStart = DateTime.UtcNow.AddMonths(-1),
        });
        await db.SaveChangesAsync();
    }

    private async Task<string> SupplierEmailAsync(Guid supplierOrgId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return db.SupplierProfiles.Single(p => p.OrgId == supplierOrgId).Email;
    }

    private async Task<(string UserId, Guid OrgId)> SeedSupplierAsync(ServiceRequestWorld world, bool trusted)
    {
        var supplier = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (trusted)
        {
            db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(world.HostOrgId, supplier.OrgId));
        }
        else
        {
            var profile = db.SupplierProfiles.Single(p => p.OrgId == supplier.OrgId);
            profile.GuestPortalMarketplaceEnabled = false;
        }

        foreach (var weekday in Enum.GetValues<DayOfWeek>())
            db.SupplierWorkingHours.Add(new SupplierWorkingHours { OrgId = supplier.OrgId, Weekday = weekday, StartMinute = 8 * 60, EndMinute = 18 * 60 });
        db.SupplierSettings.Add(new SupplierSettings
        {
            OrgId = supplier.OrgId,
            MinNoticeHours = 0,
            BufferMinutes = 30,
            MaxJobsPerDay = 3,
            HorizonDays = 35,
            SlotStepMinutes = 60,
            HoursConfiguredAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return supplier;
    }
}
