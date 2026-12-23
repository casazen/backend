using System.Net;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Regulatory.External;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Regulatory;

public sealed class AlloggiatiAccountReceiptsPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    private static readonly DateTimeOffset Now = new(2026, 5, 10, 6, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task Download_StayNobodySentFromCasaZen_ArchivesTheReceiptOfItsDayOnceAndTouchesNoReport()
    {
        using var scope = factory.Services.CreateScope();
        var (db, account) = await SeedAsync(scope, arrivedDaysAgo: 2);
        var portal = new Portal();
        var receipts = Receipts(db, portal);

        Assert.Contains(new AlloggiatiAccountTarget(account.OrgId, account.AccountKey), await receipts.AccountsAsync(default));
        Assert.Equal(1, await receipts.DownloadAsync(new(account.OrgId, account.AccountKey), default));
        Assert.Equal(0, await receipts.DownloadAsync(new(account.OrgId, account.AccountKey), default));

        Assert.Equal(1, portal.Downloads);
        var archived = await db.AlloggiatiReceipts.AsNoTracking().SingleAsync(r => r.AccountKey == account.AccountKey);
        Assert.Equal(new DateTime(2026, 5, 8, 0, 0, 0, DateTimeKind.Utc), archived.ReceiptDate);
        Assert.True((await Reload(db, account)).LastVerificationOk);
        Assert.False(await db.AlloggiatiWebReports.AnyAsync(r => r.ReceiptId == archived.Id));
    }

    [PostgresFact]
    public async Task Download_NoReceiptOnTheArrivalDay_LooksAtTheDayAfterAndNeverAtToday()
    {
        using var scope = factory.Services.CreateScope();
        var (db, account) = await SeedAsync(scope, arrivedDaysAgo: 2);
        var portal = new Portal { MissingDays = { "2026-05-08" } };
        Assert.Equal(1, await Receipts(db, portal).DownloadAsync(new(account.OrgId, account.AccountKey), default));
        Assert.Equal(new DateTime(2026, 5, 9, 0, 0, 0, DateTimeKind.Utc),
            (await db.AlloggiatiReceipts.AsNoTracking().SingleAsync(r => r.AccountKey == account.AccountKey)).ReceiptDate);

        var (_, yesterday) = await SeedAsync(scope, arrivedDaysAgo: 1);
        var empty = new Portal { MissingDays = { "2026-05-09" } };
        Assert.Equal(0, await Receipts(db, empty).DownloadAsync(new(yesterday.OrgId, yesterday.AccountKey), default));
        Assert.Equal(1, empty.Downloads);
    }

    [PostgresFact]
    public async Task Download_RefusedPassword_IsToldOnceAndNeverTriedAgain()
    {
        using var scope = factory.Services.CreateScope();
        var (db, account) = await SeedAsync(scope, arrivedDaysAgo: 2);
        var portal = new Portal { RefusesLogin = true };
        var receipts = Receipts(db, portal);
        var target = new AlloggiatiAccountTarget(account.OrgId, account.AccountKey);

        await Assert.ThrowsAsync<InvalidDataException>(() => receipts.DownloadAsync(target, default));
        Assert.Equal(0, await receipts.DownloadAsync(target, default));

        Assert.Equal(1, portal.Logins);
        Assert.False((await Reload(db, account)).LastVerificationOk);
        Assert.DoesNotContain(target, await receipts.AccountsAsync(default));
    }

    [PostgresTheory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Download_OutsideProductionOrWithTheFlagOff_NeverCallsThePortal(bool production, bool flag)
    {
        using var scope = factory.Services.CreateScope();
        var (db, account) = await SeedAsync(scope, arrivedDaysAgo: 2);
        var portal = new Portal();
        var receipts = Receipts(db, portal, production, flag);

        Assert.Empty(await receipts.AccountsAsync(default));
        Assert.Equal(0, await receipts.DownloadAsync(new(account.OrgId, account.AccountKey), default));
        Assert.Equal(0, portal.Logins);
    }

    private static Task<PropertyQuesturaCredentials> Reload(AppDbContext db, PropertyQuesturaCredentials account) =>
        db.PropertyQuesturaCredentials.AsNoTracking().SingleAsync(c => c.Id == account.Id);

    private async Task<(AppDbContext Db, PropertyQuesturaCredentials Account)> SeedAsync(IServiceScope scope, int arrivedDaysAgo)
    {
        var seed = await factory.SeedConfirmedBookingWithTokenAsync(completeGuestData: true);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stay = await db.Bookings.SingleAsync(b => b.Id == seed.BookingId);
        stay.CheckInDate = new FixedClock().TodayInRome().AddDays(-arrivedDaysAgo);
        stay.CheckOutDate = stay.CheckInDate.AddDays(5);
        var account = new PropertyQuesturaCredentials
        {
            OrgId = stay.OrgId,
            PropertyId = stay.PropertyId,
            AccountKey = Guid.NewGuid(),
            Username = "synthetic",
            Password = "local",
            WsKey = "fixture",
        };
        db.Add(account);
        await db.SaveChangesAsync();
        return (db, account);
    }

    private static AlloggiatiAccountReceipts Receipts(AppDbContext db, Portal portal, bool production = true, bool flag = true)
    {
        var storage = new Mock<IFileStorage>();
        storage.Setup(s => s.PutAsync(StorageBucket.Private, It.IsAny<string>(), It.IsAny<Stream>(), "application/pdf", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var flags = Mock.Of<IFeatureFlags>(f => f.IsEnabled(FeatureFlags.HostTaskAutomation) == flag);
        return new AlloggiatiAccountReceipts(db, new DirectAlloggiatiSoap(new HttpClient(portal)), storage.Object, new AlloggiatiReceiptDownloads(production), flags, new FixedClock());
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Portal : HttpMessageHandler
    {
        public HashSet<string> MissingDays { get; } = [];
        public bool RefusesLogin { get; init; }
        public int Logins { get; private set; }
        public int Downloads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var op = request.Headers.GetValues("SOAPAction").Single().Trim('"').Split('/').Last();
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            string content;
            if (op == "GenerateToken")
            {
                Logins++;
                content = RefusesLogin
                    ? "<GenerateTokenResult></GenerateTokenResult><result><esito>false</esito></result>"
                    : "<GenerateTokenResult><token>local</token></GenerateTokenResult><result><esito>true</esito></result>";
            }
            else
            {
                Downloads++;
                content = MissingDays.Any(body.Contains)
                    ? "<RicevutaResult><esito>false</esito></RicevutaResult>"
                    : "<RicevutaResult><esito>true</esito></RicevutaResult><PDF>JVBERi0x</PDF>";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body><{op}Response xmlns='AlloggiatiService'>{content}</{op}Response></s:Body></s:Envelope>",
                    Encoding.UTF8, "text/xml"),
            };
        }
    }
}
