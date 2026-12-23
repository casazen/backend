using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Fiscal.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Fiscal;

public class PlatformInvoiceStatesPostgresTests
{
    [PostgresFact]
    public async Task ListAndCounts_UseTheStateTheConsoleShows()
    {
        await using var database = PostgresTestDatabase.CreateMigrated("invoicestates");
        var orgId = Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new User { Id = "auth0|staff", Email = "staff@example.com", FirstName = "Sara", LastName = "Test" });
            seed.Orgs.Add(new OrgEntity
            {
                Id = orgId,
                Name = "TEST Agenzia",
                Slug = "test-agenzia",
                DisplayName = "TEST Agenzia",
                ContactEmail = "org@example.com",
                PlanTier = PlanTier.Starter,
            });
            PlatformInvoice Row(string status, string? dispatch = null, bool? trial = null, string? draft = null, string? commission = null)
            {
                var row = new PlatformInvoice
                {
                    OrgId = orgId,
                    StripeInvoiceId = commission is null ? $"in_TEST{Guid.NewGuid():N}" : null,
                    VatTreatment = PlatformInvoiceVatTreatments.Taxed,
                    SdiStatus = status,
                    DispatchState = dispatch,
                    ApprovedSandbox = trial,
                    DraftJson = draft,
                    CommissionKey = commission,
                    AutomationKind = commission is null ? null : "commission",
                };
                PlatformInvoiceHistory.Append(row, "issued", "auth0|staff", DateTime.UtcNow);
                PlatformInvoiceHistory.Append(row, "delivered", null, DateTime.UtcNow);
                return row;
            }

            seed.PlatformInvoices.AddRange(
                Row(PlatformInvoiceSdiStatuses.Delivered, "live", false),
                Row(PlatformInvoiceSdiStatuses.Delivered, "sandbox", true),
                Row(PlatformInvoiceSdiStatuses.Failed, PlatformInvoiceStates.Uncertain),
                Row(PlatformInvoiceSdiStatuses.Submitted, PlatformInvoiceStates.Sending),
                Row(PlatformInvoiceSdiStatuses.Delivered, PlatformInvoiceStates.NonDelivery),
                Row(PlatformInvoiceSdiStatuses.Review, draft: "{}"),
                Row(PlatformInvoiceSdiStatuses.Review, commission: PlatformCommissionKeys.For(new DateOnly(2026, 11, 1), orgId, "EUR", guarantee: false)));
            await seed.SaveChangesAsync();
        }

        await using var db = database.CreateContext();
        var service = TestPlatformInvoices.Create(db, Mock.Of<IStripeBillingService>());

        var counts = await service.CountAsync(new PlatformInvoiceFilter(orgId));
        string[] states = ["delivered", "simulated", "uncertain", "sending", "non_delivery", "draft", "review"];
        Assert.Equal(7, counts.All);
        Assert.Equal(states.Order(), counts.States.Keys.Order());
        Assert.All(counts.States.Values, count => Assert.Equal(1, count));
        foreach (var state in states)
            Assert.Equal(1, (await service.ListAsync(null, null, 1, 25, orgId, null, state: state)).TotalCount);
        Assert.Equal(3, (await service.ListAsync(PlatformInvoiceSdiStatuses.Delivered, null, 1, 25, orgId, null)).TotalCount);
        Assert.Equal(1, (await service.CountAsync(new PlatformInvoiceFilter(orgId, Origin: PlatformInvoiceOrigins.Commission))).All);

        var page = await service.ListAsync(null, null, 1, 25, orgId, null);
        Assert.Equal("Sara T.", Assert.Single(await service.ActorNamesAsync(page.Items)).Value);

        var register = new PlatformFiscalRegister(db);
        var commissions = await register.ListAsync(null, null, null, 1, default, origin: PlatformInvoiceOrigins.Commission);
        Assert.Equal((PlatformInvoiceOrigins.Commission, true), (Assert.Single(commissions.Items).Source, commissions.Items[0].Origin!.StartsWith("2026-11", StringComparison.Ordinal)));
        Assert.Equal("sandbox", Assert.Single((await register.ListAsync(null, null, null, 1, default, state: PlatformInvoiceStates.Simulated)).Items).DispatchState);
    }
}
