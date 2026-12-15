using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class StaffConsoleFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.StaffConsole}"] = "true",
        }));
    }
}

public class AdminPlatformDisabledTests(CasazenWebApplicationFactory factory)
    : IClassFixture<CasazenWebApplicationFactory>
{
    [Theory]
    [InlineData("/api/admin/platform-issuance/draft")]
    [InlineData("/api/admin/platform-issuance/settings")]
    [InlineData("/api/admin/overview")]
    [InlineData("/api/admin/workspaces")]
    [InlineData("/api/admin/platform-invoices/sdi-config")]
    public async Task PlatformReads_FlagOff_AreUnavailableToAdmins(string url)
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
    }
}

public class AdminPlatformIntegrationTests(StaffConsoleFactory factory)
    : IClassFixture<StaffConsoleFactory>
{
    private const string Directory = "/api/admin/workspaces";
    private const string Overview = "/api/admin/overview";

    [Theory]
    [InlineData(Directory)]
    [InlineData("/api/admin/platform-issuance/draft")]
    [InlineData("/api/admin/platform-issuance/settings")]
    [InlineData(Overview)]
    public async Task PlatformReads_RequirePlatformAdmin(string url)
    {
        using var anonymous = factory.CreateClient();
        using var owner = factory.CreateAuthenticatedClient("auth0|workspace-owner", "PropertyOwner");
        using var staff = factory.CreateAuthenticatedClient("auth0|workspace-staff", "Staff");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(url)).StatusCode);
    }

    [Theory]
    [InlineData("subscriptionStatus=1")]
    [InlineData("subscriptionStatus=Unknown")]
    [InlineData("planTier=Pro,Scale")]
    public async Task Directory_RejectsInvalidFilters(string query)
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"{Directory}?{query}")).StatusCode);
    }

    [Fact]
    public async Task Directory_PagesAndFiltersWorkspaces_UsesActualPlanPolicy()
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        var first = await factory.SeedOrgForOwnerAsync("directory-a");
        var second = await factory.SeedOrgForOwnerAsync("directory-b");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var live = await db.Orgs.SingleAsync(o => o.Id == first.Id);
            live.PlanTier = PlanTier.Pro;
            live.SubscriptionStatus = SubscriptionStatus.Active;
            live.SubscriptionId = "sub_directory";
            live.ContactEmail = "live@example.com";
            live.BillingFiscalCode = "PRIVATE";
            var canceled = await db.Orgs.SingleAsync(o => o.Id == second.Id);
            canceled.PlanTier = PlanTier.Scale;
            canceled.SubscriptionStatus = SubscriptionStatus.Canceled;
            db.OrgMembers.Add(new OrgMember { OrgId = first.Id, UserId = "directory-a", Role = OrgRole.Owner });
            db.PlatformInvoices.Add(Invoice(first.Id, "eur", 10m, PlatformInvoiceSdiStatuses.ManualIssued, DateTime.UnixEpoch));
            await db.SaveChangesAsync();
        }

        var page = await admin.GetFromJsonAsync<PagedResultDto<AdminWorkspaceDto>>($"{Directory}?search=DIRECTORY-&page=0&pageSize=1");
        Assert.Equal(1, page!.Page);
        Assert.Equal(2, page.TotalCount);
        var next = await admin.GetFromJsonAsync<PagedResultDto<AdminWorkspaceDto>>($"{Directory}?search=directory-&page=2&pageSize=1");
        Assert.NotEqual(Assert.Single(page.Items).Id, Assert.Single(next!.Items).Id);
        var beyond = await admin.GetFromJsonAsync<PagedResultDto<AdminWorkspaceDto>>($"{Directory}?page={int.MaxValue}&pageSize=500");
        Assert.Empty(beyond!.Items);
        Assert.Equal(100, beyond.PageSize);

        var body = await admin.GetFromJsonAsync<JsonElement>($"{Directory}?search=LIVE%40&subscriptionStatus=active&planTier=Pro");
        var workspace = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(first.Id, workspace.GetProperty("id").GetGuid());
        Assert.Equal(1, workspace.GetProperty("activeMembers").GetInt32());
        Assert.Equal(1, workspace.GetProperty("invoiceCount").GetInt32());
        Assert.True(workspace.GetProperty("managedByStripe").GetBoolean());
        Assert.Empty(workspace.GetProperty("availablePlanTiers").EnumerateArray());
        Assert.False(workspace.TryGetProperty("subscriptionId", out _));
        Assert.False(workspace.TryGetProperty("billingFiscalCode", out _));

        var byId = await admin.GetFromJsonAsync<PagedResultDto<AdminWorkspaceDto>>($"{Directory}?search={second.Id}");
        var row = Assert.Single(byId!.Items);
        Assert.Equal(second.Id, row.Id);
        Assert.Equal("Scale", row.PlanTier);
        Assert.Equal("Starter", row.PaidTier);
        Assert.Equal(["Starter"], row.AvailablePlanTiers);
        Assert.Equal(0, row.InvoiceCount);
    }

    [Fact]
    public async Task WorkspaceUsers_FilterUsesPrimaryAndSupplierWorkspaceBeforePagination()
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        var company = await factory.SeedOrgForOwnerAsync("work-team");
        var provider = await factory.SeedOrgForOwnerAsync("work-supplier");
        await factory.SeedOrgForOwnerAsync("work-outsider");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Users.SingleAsync(u => u.OrgId == company.Id)).SupplierOrgId = provider.Id;
            await db.SaveChangesAsync();
        }

        var primary = await admin.GetFromJsonAsync<JsonElement>($"/api/users?orgId={company.Id}");
        var row = Assert.Single(primary.GetProperty("items").EnumerateArray());
        Assert.Equal("work-team", row.GetProperty("id").GetString());
        var supplier = await admin.GetFromJsonAsync<JsonElement>($"/api/users?orgId={provider.Id}&pageSize=1");
        Assert.Equal(2, supplier.GetProperty("totalCount").GetInt32());
        Assert.Single(supplier.GetProperty("items").EnumerateArray());
        var unknown = await admin.GetFromJsonAsync<JsonElement>($"/api/users?orgId={Guid.NewGuid()}");
        Assert.Empty(unknown.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Overview_CountsAcrossWorkspaces_OnlySumsThisMonthsEuroInvoices()
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        var before = (await admin.GetFromJsonAsync<AdminOverview>(Overview))!;
        var first = await factory.SeedOrgForOwnerAsync("overview-a");
        var second = await factory.SeedOrgForOwnerAsync("overview-b");
        var today = TimeProvider.System.TodayInRomeAsDateOnly();
        var start = RomeCalendar.StartOfDayUtc(new DateOnly(today.Year, today.Month, 1));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Orgs.SingleAsync(o => o.Id == first.Id)).SubscriptionStatus = SubscriptionStatus.PastDue;
            (await db.Orgs.SingleAsync(o => o.Id == second.Id)).SubscriptionStatus = SubscriptionStatus.Trialing;
            var review = Invoice(first.Id, "eur", 42.50m, PlatformInvoiceSdiStatuses.Failed, start);
            review.TaxReviewReason = "review";
            var commission = Invoice(second.Id, "EUR", 5m, PlatformInvoiceSdiStatuses.Delivered, start);
            commission.AutomationKind = "commission";
            commission.StripeInvoiceId = null;
            commission.CommissionKey = $"test/{Guid.NewGuid():N}/EUR";
            db.PlatformInvoices.AddRange(
                review,
                commission,
                Invoice(second.Id, "eur", 1m, PlatformInvoiceSdiStatuses.Queued, start),
                Invoice(second.Id, "eur", 2m, PlatformInvoiceSdiStatuses.Ready, start),
                Invoice(second.Id, "eur", 3m, PlatformInvoiceSdiStatuses.Review, start),
                Invoice(second.Id, "eur", 4m, PlatformInvoiceSdiStatuses.Rejected, start),
                Invoice(second.Id, "usd", 200m, PlatformInvoiceSdiStatuses.Pending, start),
                Invoice(second.Id, "EUR", 9.99m, PlatformInvoiceSdiStatuses.ManualRequired, start),
                Invoice(first.Id, "eur", 400m, PlatformInvoiceSdiStatuses.Submitted, start.AddSeconds(-1)));
            await db.SaveChangesAsync();
        }

        var current = (await admin.GetFromJsonAsync<AdminOverview>(Overview))!;
        Assert.Equal(before.TotalWorkspaces + 2, current.TotalWorkspaces);
        Assert.Equal(before.ActiveUsers + 2, current.ActiveUsers);
        Assert.Equal(before.PastDueSubscriptions + 1, current.PastDueSubscriptions);
        Assert.Equal(before.TrialingSubscriptions + 1, current.TrialingSubscriptions);
        Assert.Equal(before.TotalInvoices + 9, current.TotalInvoices);
        Assert.Equal(before.TaxReview + 1, current.TaxReview);
        Assert.Equal(before.SdiManualRequired + 1, current.SdiManualRequired);
        Assert.Equal(before.SdiPending + 1, current.SdiPending);
        Assert.Equal(before.SdiFailed + 1, current.SdiFailed);
        Assert.Equal(before.SdiSubmitted + 1, current.SdiSubmitted);
        Assert.Equal(before.SdiQueued + 1, current.SdiQueued);
        Assert.Equal(before.SdiReady + 1, current.SdiReady);
        Assert.Equal(before.SdiReview + 1, current.SdiReview);
        Assert.Equal(before.SdiRejected + 1, current.SdiRejected);
        Assert.Equal(before.SdiDelivered + 1, current.SdiDelivered);
        Assert.Equal(before.MonthInvoices + 8, current.MonthInvoices);
        Assert.Equal(before.MonthGrossEur + 67.49m, current.MonthGrossEur);
    }

    private static PlatformInvoice Invoice(Guid orgId, string currency, decimal total, string status, DateTime createdAt) =>
        new()
        {
            OrgId = orgId,
            StripeInvoiceId = $"in_{Guid.NewGuid():N}",
            Currency = currency,
            TotalAmount = total,
            SdiStatus = status,
            CreatedAt = createdAt,
        };
}
