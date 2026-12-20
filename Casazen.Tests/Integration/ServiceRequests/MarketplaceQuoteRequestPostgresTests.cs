using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Integration.ServiceRequests;

public sealed class MarketplaceQuoteRequestFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:MarketplaceQuoteRequest"] = "true" }));
    }
}

public class MarketplaceQuoteRequestPostgresTests(MarketplaceQuoteRequestFactory factory, CasazenWebApplicationFactory flagOff)
    : IClassFixture<MarketplaceQuoteRequestFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresFact]
    public async Task Create_QuoteWithoutService_GoesToTheSupplierAsAQuoteRequest_AndTheSupplierAnswersWithAQuote()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync("/api/service-requests", Body(world));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        var created = JsonSerializer.Deserialize<JsonElement>(text);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("Quote", created.GetProperty("kind").GetString());
        Assert.Equal("Richiesto", created.GetProperty("status").GetString());

        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(ServiceRequestKind.Quote, stored.Kind);
        Assert.Null(stored.ServiceListingId);
        Assert.Null(stored.GroupId);
        Assert.False(stored.AutoAccepted);

        using var supplier = factory.Supplier(world);
        var inbox = await supplier.GetFromJsonAsync<JsonElement>($"/api/supplier/inbox/{id}");
        Assert.Equal("Quote", inbox.GetProperty("kind").GetString());

        var quote = await supplier.PostAsJsonAsync($"/api/service-requests/{id}/quote", new
        {
            lines = new[] { new { label = "Sopralluogo e riparazione TEST", amountCents = 9000 } },
            note = "Prezzo indicativo",
        });
        Assert.True(quote.IsSuccessStatusCode, await quote.Content.ReadAsStringAsync());

        var detail = await host.GetFromJsonAsync<JsonElement>($"/api/service-requests/{id}");
        Assert.Equal(9000, detail.GetProperty("quote").GetProperty("totalCents").GetInt32());
    }

    [PostgresFact]
    public async Task Create_QuoteWithAService_IsRefused()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var response = await host.PostAsJsonAsync("/api/service-requests", Body(world, world.ListingId));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(ServiceRequestErrorCodes.QuoteHasService, await response.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Create_QuoteForAPropertyOfAnotherOrg_IsNotCreated()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var strangerId = $"auth0|quote-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, "PropertyOwner");

        var response = await stranger.PostAsJsonAsync("/api/service-requests", Body(world));

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"answered {(int)response.StatusCode}");
    }

    [PostgresFact]
    public async Task Create_QuoteWithTheFlagOff_IsNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(flagOff);
        using var host = flagOff.Host(world);

        var response = await host.PostAsJsonAsync("/api/service-requests", Body(world));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static object Body(ServiceRequestWorld world, Guid? serviceListingId = null) => new
    {
        propertyId = world.PropertyId,
        bookingId = world.BookingId,
        supplierOrgId = world.SupplierOrgId,
        category = "plumbing",
        notes = "Perdita sotto il lavello TEST",
        serviceListingId,
        kind = "Quote",
    };
}
