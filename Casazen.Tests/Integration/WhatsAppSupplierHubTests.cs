using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Messages;
using Casazen.Tests.Unit.Services;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WhatsAppSupplierHubTests
{
    [PostgresFact]
    public async Task ListAsync_SupplierFilter_KeepsOnlyChatsLinkedToASupplierAndNamesIt()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var host = HostScopeScenario.NewOrg("Host", "wa-supplier-host");
        var plumber = HostScopeScenario.NewOrg("Idraulica", "wa-supplier-plumber", OrgType.Supplier);
        var cleaner = HostScopeScenario.NewOrg("Pulizie", "wa-supplier-cleaner", OrgType.Supplier);
        db.Orgs.AddRange(host, plumber, cleaner);
        db.SupplierProfiles.Add(new SupplierProfile { OrgId = plumber.Id, LegalName = "Idraulica Rossi Srl", Email = "rossi@example.com", Phone = "+39 06 111111" });
        db.SupplierProfiles.Add(new SupplierProfile { OrgId = cleaner.Id, LegalName = "Pulizie Lago Snc", Email = "lago@example.com", Phone = "+39 06 222222" });
        var now = DateTime.UtcNow;
        var plumberChat = Thread(host.Id, "393330000010", "Mario", now.AddMinutes(-1));
        var cleanerChat = Thread(host.Id, "393330000011", "Anna", now.AddMinutes(-2));
        var guestChat = Thread(host.Id, "393330000012", "Ospite", now);
        db.WhatsAppThreads.AddRange(plumberChat, cleanerChat, guestChat);
        db.WhatsAppThreadLinks.AddRange(
            new WhatsAppThreadLink { OrgId = host.Id, ThreadId = plumberChat.Id, SupplierId = plumber.Id },
            new WhatsAppThreadLink { OrgId = host.Id, ThreadId = cleanerChat.Id, SupplierId = cleaner.Id });
        await db.SaveChangesAsync();

        var scope = new HostScope(host.Id);
        var hub = MessageHubTestKit.Service(db, flags: new TestFeatureFlags(FeatureFlags.WhatsAppHub));

        var suppliers = await hub.ListAsync(scope, new MessageHubFilter(Suppliers: true), 1, 20);
        Assert.Equal(2, suppliers.TotalCount);
        Assert.Equal(new[] { "Idraulica Rossi Srl", "Pulizie Lago Snc" }, suppliers.Items.Select(i => i.SupplierName).ToArray());

        var others = await hub.ListAsync(scope, new MessageHubFilter(Suppliers: false), 1, 20);
        var other = Assert.Single(others.Items);
        Assert.Equal(guestChat.Id, other.Key.Id);
        Assert.Null(other.SupplierName);

        var one = await hub.ListAsync(scope, new MessageHubFilter(SupplierId: cleaner.Id), 1, 20);
        Assert.Equal(cleanerChat.Id, Assert.Single(one.Items).Key.Id);

        var unlinkedWithASupplierSelected = await hub.ListAsync(
            scope, new MessageHubFilter(Suppliers: false, SupplierId: cleaner.Id), 1, 20);
        Assert.Equal(guestChat.Id, Assert.Single(unlinkedWithASupplierSelected.Items).Key.Id);

        var byName = await hub.ListAsync(scope, new MessageHubFilter(Query: "idraulica"), 1, 20);
        Assert.Equal(plumberChat.Id, Assert.Single(byName.Items).Key.Id);

        var otherOrg = HostScopeScenario.NewOrg("Altro", "wa-supplier-other");
        db.Orgs.Add(otherOrg);
        await db.SaveChangesAsync();
        Assert.Empty((await hub.ListAsync(new HostScope(otherOrg.Id), new MessageHubFilter(Suppliers: true), 1, 20)).Items);
    }

    private static WhatsAppThread Thread(Guid orgId, string recipient, string name, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = orgId,
        PhoneNumberId = "123",
        BusinessNumber = "+390001",
        ContactHash = recipient,
        Recipient = recipient,
        DisplayName = name,
        LastInboundAt = at,
        LastMessageAt = at,
        Messages =
        [
            new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Direction = OtaMessageDirection.Inbound,
                Text = "TEST",
                SentAt = at,
                IdempotencyKey = recipient,
                ProviderKey = recipient,
            },
        ],
    };
}
