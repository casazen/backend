using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Tests.Unit.Services;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public class RoutineDocumentReminderTests
{
    [Theory]
    [InlineData(GuestCheckInSessionStatus.Completo, true)]
    [InlineData(GuestCheckInSessionStatus.AlloggiatiInviato, true)]
    [InlineData(GuestCheckInSessionStatus.InCompilazione, false)]
    public async Task AreSent_FollowsTheCheckInOfTheStay_AndOnlyInItsOrg(GuestCheckInSessionStatus status, bool sent)
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(RoutineRig.OrgA);
        await using var db = rig.NewDb();
        db.GuestCheckInSessions.Add(new GuestCheckInSession { OrgId = RoutineRig.OrgA, BookingId = booking.Id, Status = status });
        await db.SaveChangesAsync();

        Assert.Equal(sent, await GuestDocumentsState.AreSentAsync(db, RoutineRig.OrgA, booking.Id, default));
        Assert.False(await GuestDocumentsState.AreSentAsync(db, RoutineRig.OrgB, booking.Id, default));
    }

    [Theory]
    [InlineData("""{"channel":"email","onlyMissingDocuments":true}""", true)]
    [InlineData("""{"channel":"email"}""", false)]
    public async Task Simulate_GuestWhoAlreadySentTheDocuments_IsHeldBackOnlyByTheReminder(string config, bool held)
    {
        var rig = new RoutineRig();
        var guest = await rig.SeedGuestAsync(RoutineRig.OrgA);
        var booking = await rig.SeedBookingAsync(RoutineRig.OrgA, guestId: guest.Id);
        await using var db = rig.NewDb();
        db.GuestCheckInSessions.Add(new GuestCheckInSession { OrgId = RoutineRig.OrgA, BookingId = booking.Id, Status = GuestCheckInSessionStatus.Completo });
        var routine = new Routine
        {
            OrgId = RoutineRig.OrgA,
            Name = "Promemoria",
            EventType = RoutineEventType.BeforeCheckin,
            ActionsJson = $$"""[{"type":"MessageToGuest","config":{{config}}}]""",
        };
        db.Routines.Add(routine);
        await db.SaveChangesAsync();

        var result = await rig.Service(db).SimulateAsync(RoutineRig.OrgA, routine.Id, JsonSerializer.SerializeToElement(new { BookingId = booking.Id }));

        Assert.Equal(held, Assert.Single(result.Actions).Code == RoutineCodes.DocumentsComplete);
    }
}
