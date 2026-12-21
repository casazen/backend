using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Cleaning;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Integration.ServiceRequests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Cleaning;

public class BookingCleaningAssignFactory : CasazenWebApplicationFactory
{
    internal InterventionNotificationRecorder Notifications { get; } = new();

    protected virtual bool ReassignEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:DashboardCleaningAssign"] = "true",
            ["Features:InterventionPayer"] = ReassignEnabled ? "true" : "false",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton<IEmailQueue>(Notifications);
            services.RemoveAll<IPushNotificationService>();
            services.AddSingleton<IPushNotificationService>(Notifications);
        });
    }
}

public sealed class BookingCleaningReassignFactory : BookingCleaningAssignFactory
{
    protected override bool ReassignEnabled => true;
}

public class BookingCleaningAssignPostgresTests(
    BookingCleaningAssignFactory factory,
    BookingCleaningReassignFactory reassign,
    CasazenWebApplicationFactory flagOff)
    : IClassFixture<BookingCleaningAssignFactory>, IClassFixture<BookingCleaningReassignFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    private static string Url(Guid bookingId) => $"/api/bookings/{bookingId}/cleaning";

    [PostgresFact]
    public async Task Get_ListsTheSuppliersOfTheProperty_AndNoCleaningYet()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var response = await host.GetAsync(Url(world.BookingId));
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(world.PropertyId, body.GetProperty("propertyId").GetGuid());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("cleaning").ValueKind);
        var candidate = Assert.Single(
            body.GetProperty("candidates").EnumerateArray(), c => c.GetProperty("supplierOrgId").GetGuid() == world.SupplierOrgId);
        Assert.True(candidate.GetProperty("own").GetBoolean());
        Assert.False(candidate.GetProperty("isDefault").GetBoolean());
    }

    [PostgresFact]
    public async Task Assign_CreatesTheCleaningOfTheDeparture_AndTellsTheSupplier()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var response = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal("created", body.GetProperty("outcome").GetString());
        var id = body.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid();
        Assert.Equal(world.SupplierOrgId, body.GetProperty("cleaning").GetProperty("supplierOrgId").GetGuid());

        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(world.HostOrgId, stored.OrgId);
        Assert.Equal(world.BookingId, stored.BookingId);
        Assert.Equal(world.PropertyId, stored.PropertyId);
        Assert.Equal(ServiceCategories.Cleaning, stored.Category);
        Assert.NotNull(stored.ScheduledStartUtc);
        Assert.Contains(factory.Notifications.Pushes, p => p.Payload.ServiceRequestId == id && p.Audience == PushAudience.SupplierOrg(world.SupplierOrgId));

        var options = await host.GetFromJsonAsync<JsonElement>(Url(world.BookingId));
        Assert.Equal(id, options.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid());
    }

    [PostgresFact]
    public async Task Assign_Twice_KeepsOneCleaning()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var first = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });
        var second = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unchanged", secondBody.GetProperty("outcome").GetString());
        Assert.Equal(
            firstBody.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid(),
            secondBody.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid());
        Assert.Equal(1, await CleaningsOfAsync(factory, world.BookingId));
    }

    [PostgresFact]
    public async Task Assign_ConcurrentCalls_CreateOneCleaning()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var one = factory.Host(world);
        using var two = factory.Host(world);

        var responses = await Task.WhenAll(
            one.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId }),
            two.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId }));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, await CleaningsOfAsync(factory, world.BookingId));
    }

    [PostgresFact]
    public async Task Assign_ByAHostOfAnotherOrg_IsNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var strangerId = $"auth0|cleaning-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, "PropertyOwner");

        var get = await stranger.GetAsync(Url(world.BookingId));
        var put = await stranger.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        Assert.Contains(BookingCleaningAssignRules.BookingNotFound, await put.Content.ReadAsStringAsync());
        Assert.Equal(0, await CleaningsOfAsync(factory, world.BookingId));
    }

    [PostgresFact]
    public async Task Assign_ByACollaboratorWithoutTheProperty_IsForbidden()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, world.HostOrgId, OrgRole.Collaborator, ["short-rent"]);
        Guid grantedBookingId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var granted = new Property
            {
                OwnerId = world.HostUserId,
                OrgId = world.HostOrgId,
                Name = "Casa Concessa TEST",
                Address = $"Via di Prova {Guid.NewGuid():N}",
                City = ServiceRequestWorlds.Comune,
                PostalCode = "00184",
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
                NightlyRate = 80m,
                IsActive = true,
            };
            db.Properties.Add(granted);
            var booking = await db.Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == world.BookingId);
            var grantedBooking = new Booking
            {
                OrgId = world.HostOrgId,
                PropertyId = granted.Id,
                GuestId = booking.GuestId,
                CheckInDate = booking.CheckInDate,
                CheckOutDate = booking.CheckOutDate,
                NumberOfGuests = 1,
                Status = BookingStatus.Confirmed,
                Source = BookingSource.Direct,
                BasePrice = 200m,
                TotalPrice = 200m,
            };
            db.Bookings.Add(grantedBooking);
            grantedBookingId = grantedBooking.Id;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = world.HostOrgId, UserId = collaboratorId, PropertyId = granted.Id });
            var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaboratorId);
            member.PropertyScope = PropertyScope.Selected;
            await db.SaveChangesAsync();
        }

        using var collaborator = factory.CreateAuthenticatedClient(collaboratorId);

        var get = await collaborator.GetAsync(Url(world.BookingId));
        var put = await collaborator.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });

        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(0, await CleaningsOfAsync(factory, world.BookingId));
        Assert.Equal(HttpStatusCode.OK, (await collaborator.GetAsync(Url(grantedBookingId))).StatusCode);
    }

    [PostgresFact]
    public async Task Assign_ASupplierTheHostCannotReach_IsSupplierNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var stranger = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SupplierProfiles.Single(p => p.OrgId == stranger.OrgId).GuestPortalMarketplaceEnabled = false;
            await db.SaveChangesAsync();
        }

        using var host = factory.Host(world);

        var options = await host.GetFromJsonAsync<JsonElement>(Url(world.BookingId));
        var response = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = stranger.OrgId });

        Assert.DoesNotContain(options.GetProperty("candidates").EnumerateArray(), c => c.GetProperty("supplierOrgId").GetGuid() == stranger.OrgId);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ServiceRequestErrorCodes.SupplierNotFound, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CleaningsOfAsync(factory, world.BookingId));
    }

    [PostgresFact]
    public async Task Assign_AnotherSupplierWithoutReassignment_IsAConflict()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var other = await TrustedSupplierAsync(factory, world);
        using var host = factory.Host(world);
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId })).StatusCode);

        var response = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = other });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(BookingCleaningAssignRules.AlreadyAssigned, await response.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Assign_AnotherSupplierWithReassignment_MovesTheSameCleaning()
    {
        var world = await ServiceRequestWorlds.SeedAsync(reassign);
        var other = await TrustedSupplierAsync(reassign, world);
        using var host = reassign.Host(world);
        var first = await (await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId }))
            .Content.ReadFromJsonAsync<JsonElement>();

        var response = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = other });
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal("reassigned", body.GetProperty("outcome").GetString());
        var id = body.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid();
        Assert.Equal(first.GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid(), id);
        Assert.Equal(other, (await reassign.LoadRequestAsync(id)).SupplierOrgId);
        Assert.Equal(1, await CleaningsOfAsync(reassign, world.BookingId));
    }

    [PostgresFact]
    public async Task Assign_ACancelledStay_IsRefused()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == world.BookingId)).Status = BookingStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        using var host = factory.Host(world);

        var response = await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(BookingCleaningAssignRules.StayNotDue, await response.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task FlagOff_TheEndpointsAreNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(flagOff);
        using var host = flagOff.Host(world);

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(Url(world.BookingId))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.PutAsJsonAsync(Url(world.BookingId), new { supplierOrgId = world.SupplierOrgId })).StatusCode);
        Assert.Equal(0, await CleaningsOfAsync(flagOff, world.BookingId));
    }

    private static async Task<int> CleaningsOfAsync(CasazenWebApplicationFactory factory, Guid bookingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ServiceRequests.IgnoreQueryFilters()
            .CountAsync(r => r.BookingId == bookingId && r.Category == ServiceCategories.Cleaning);
    }

    private static async Task<Guid> TrustedSupplierAsync(CasazenWebApplicationFactory factory, ServiceRequestWorld world)
    {
        var supplier = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(world.HostOrgId, supplier.OrgId));
        await db.SaveChangesAsync();
        return supplier.OrgId;
    }
}
