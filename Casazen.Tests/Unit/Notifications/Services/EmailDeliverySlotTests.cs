using Casazen.Infrastructure.Notifications.Services;
using Casazen.Tests.Unit.Push;
using Xunit;

namespace Casazen.Tests.Unit.Notifications.Services;

public class EmailDeliverySlotTests
{
    [Fact]
    public async Task Releasing_an_old_claim_does_not_remove_its_renewal()
    {
        using var kit = new InAppNotificationTestKit();
        var slot = new EmailDeliverySlot(kit.Db, Guid.NewGuid(), "host", "thread");
        var at = InAppNotificationTestKit.Now.AddTicks(7);
        var interval = TimeSpan.FromMinutes(15);
        var ct = CancellationToken.None;

        Assert.True(await slot.ClaimAsync(at, ct, interval));
        Assert.False(await slot.ClaimAsync(at.AddMinutes(14), ct, interval));
        Assert.True(await slot.ClaimAsync(at + interval, ct, interval));

        await slot.ReleaseAsync(ct, at);
        Assert.False(await slot.ClaimAsync(at + interval, ct, interval));
        await slot.ReleaseAsync(ct, at + interval);
        Assert.True(await slot.ClaimAsync(at + interval, ct, interval));
    }

    [Fact]
    public async Task Pruning_only_affects_the_same_organization_and_recipient()
    {
        using var kit = new InAppNotificationTestKit();
        var org = Guid.NewGuid();
        var original = new EmailDeliverySlot(kit.Db, org, "host", "event");
        var colleague = new EmailDeliverySlot(kit.Db, org, "other", "event");
        var elsewhere = new EmailDeliverySlot(kit.Db, Guid.NewGuid(), "host", "event");
        var at = InAppNotificationTestKit.Now;
        var ct = CancellationToken.None;

        foreach (var slot in new[] { original, colleague, elsewhere })
            Assert.True(await slot.ClaimAsync(at, ct));

        var later = at.AddDays(8);
        Assert.True(await new EmailDeliverySlot(kit.Db, org, "host", "next").ClaimAsync(later, ct));
        Assert.True(await original.ClaimAsync(later, ct));
        Assert.False(await colleague.ClaimAsync(later, ct));
        Assert.False(await elsewhere.ClaimAsync(later, ct));
    }
}
