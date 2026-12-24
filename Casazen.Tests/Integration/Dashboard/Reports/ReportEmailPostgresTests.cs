using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Entities;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Dashboard.Reports;

public sealed class ReportEmailPostgresTests(ReportEmailPostgresTests.Factory factory) : IClassFixture<ReportEmailPostgresTests.Factory>
{
    private static readonly DateOnly SendDay = new(2027, 1, 1);

    [PostgresFact]
    public async Task Deliver_SendsOnePdfForThePeriod_HoweverManyRuns()
    {
        var (host, orgId, address) = await SubscribedHostAsync();

        var opened = await OpenAsync(orgId);
        var again = await OpenAsync(orgId);
        await DeliverAsync(Assert.Single(opened));
        await DeliverAsync(opened[0]);
        var afterwards = await OpenAsync(orgId);

        Assert.Equal(opened, again);
        Assert.Empty(afterwards);
        var sent = Assert.Single(factory.Sent, s => s.To == address);
        Assert.Equal("application/pdf", sent.File.ContentType);
        Assert.Equal("%PDF"u8.ToArray(), sent.File.Content.Take(4).ToArray());
        Assert.Equal($"report-email/{opened[0]:N}", sent.Key);
        var row = await RowAsync(opened[0]);
        Assert.Equal((ReportEmailDeliveryStatus.Sent, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), (row.Status, row.PeriodStart, row.PeriodEnd));
        Assert.NotEqual(string.Empty, host);
    }

    [PostgresFact]
    public async Task Deliver_TurnedOffMeanwhile_SendsNothing()
    {
        var (host, orgId, address) = await SubscribedHostAsync();
        var delivery = Assert.Single(await OpenAsync(orgId));
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReportEmailService>().DisableAsync(orgId, host);

        await DeliverAsync(delivery);

        Assert.DoesNotContain(factory.Sent, s => s.To == address);
        Assert.Equal((ReportEmailDeliveryStatus.Skipped, "turned_off"), await OutcomeAsync(delivery));
    }

    [PostgresFact]
    public async Task Deliver_RecipientWhoLostTheAccess_SendsNothing()
    {
        var (_, orgId, _) = await SubscribedHostAsync();
        string address;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var admin = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Admin, ["short-rent"]);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            address = (await db.Users.SingleAsync(u => u.Id == admin)).Email;
            (await db.ReportEmailSubscriptions.SingleAsync(s => s.OrgId == orgId)).RecipientUserId = admin;
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IOrgMembershipService>().DeactivateAsync(admin);
        }

        var delivery = Assert.Single(await OpenAsync(orgId));
        await DeliverAsync(delivery);

        Assert.DoesNotContain(factory.Sent, s => s.To == address);
        Assert.Equal((ReportEmailDeliveryStatus.Skipped, "no_permission"), await OutcomeAsync(delivery));
    }

    [PostgresFact]
    public async Task Deliver_ProviderBusy_IsTriedAgainWithTheSameKey()
    {
        var (_, orgId, address) = await SubscribedHostAsync();
        var delivery = Assert.Single(await OpenAsync(orgId));

        factory.Busy = true;
        try
        {
            await Assert.ThrowsAsync<EmailDeliveryException>(() => DeliverAsync(delivery));
        }
        finally
        {
            factory.Busy = false;
        }

        Assert.Equal(ReportEmailDeliveryStatus.Pending, (await RowAsync(delivery)).Status);
        await DeliverAsync(delivery);

        Assert.Equal(ReportEmailDeliveryStatus.Sent, (await RowAsync(delivery)).Status);
        Assert.Single(factory.Sent.Where(s => s.To == address).Select(s => s.Key).Distinct());
    }

    private async Task<(string Host, Guid OrgId, string Address)> SubscribedHostAsync()
    {
        var host = $"auth0|report-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(host);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReportEmailSubscriptions.Add(new ReportEmailSubscription
        {
            OrgId = property.OrgId,
            UserId = host,
            RecipientUserId = host,
            Frequency = ReportEmailFrequency.Monthly,
            Parts = ReportEmailParts.Overview | ReportEmailParts.Margins | ReportEmailParts.Collections,
            Enabled = true,
            EnabledAt = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
        return (host, property.OrgId, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == host)).Email);
    }

    private async Task<IReadOnlyList<Guid>> OpenAsync(Guid orgId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<IReportEmailService>().OpenDueDeliveriesAsync(SendDay);
        var mine = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReportEmailDeliveries.AsNoTracking()
            .Where(d => d.OrgId == orgId).Select(d => d.Id).ToListAsync();
        return opened.Where(mine.Contains).ToList();
    }

    private async Task DeliverAsync(Guid delivery)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReportEmailService>().DeliverAsync(delivery);
    }

    private async Task<ReportEmailDelivery> RowAsync(Guid delivery)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReportEmailDeliveries.AsNoTracking().SingleAsync(d => d.Id == delivery);
    }

    private async Task<(ReportEmailDeliveryStatus, string?)> OutcomeAsync(Guid delivery)
    {
        var row = await RowAsync(delivery);
        return (row.Status, row.Reason);
    }

    public sealed class Factory : CasazenWebApplicationFactory
    {
        public List<(string To, EmailFile File, string Key)> Sent { get; } = [];

        public bool Busy { get; set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:ReportsSuite"] = "true" }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 7, 0, 0, TimeSpan.Zero)));
                var email = new Mock<IEmailService>();
                email.Setup(e => e.SendOnceWithFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailFile>(), It.IsAny<string>()))
                    .ReturnsAsync((string to, string _, string _, EmailFile file, string key) =>
                    {
                        if (Busy)
                            return new EmailSendResult(false, "busy", IsTransient: true);
                        Sent.Add((to, file, key));
                        return EmailSendResult.Sent();
                    });
                services.RemoveAll<IEmailService>();
                services.AddSingleton(email.Object);
            });
        }
    }
}
