using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration;

public class OwnerMonthlyStatementPostgresTests
{
    [PostgresFact]
    public async Task StatementScheduleAndBalances_OnPostgres_ReadTheLedgerThePayoutsAndTheirBankFile()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var host = new Casazen.Core.Entities.Org { Slug = $"owner-statement-{Guid.NewGuid():N}", Name = "TEST Agenzia" };
        db.Orgs.Add(host);
        await db.SaveChangesAsync();

        var property = new Property { OrgId = host.Id, OwnerId = "auth0|agency", Name = "TEST Casa Lago", Address = "Via 1", City = "Como", Currency = "EUR" };
        var owner = new PropertyOwner { OrgId = host.Id, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" };
        var guest = new Guest { OrgId = host.Id, FirstName = "Test", LastName = "Guest", Email = $"{Guid.NewGuid():N}@example.com" };
        db.AddRange(property, owner, guest);
        db.PropertyOwnerships.Add(new PropertyOwnership
        {
            OrgId = host.Id,
            PropertyId = property.Id,
            PropertyOwnerId = owner.Id,
            SharePercent = 100m,
            OwnershipStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        var booking = new Booking
        {
            OrgId = host.Id,
            PropertyId = property.Id,
            GuestId = guest.Id,
            CheckInDate = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc),
            CheckOutDate = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.BookingCom,
            BasePrice = 500m,
            TotalPrice = 500m,
        };
        db.Bookings.Add(booking);
        var version = new OwnerStatementVersion
        {
            OrgId = host.Id,
            PropertyOwnerId = owner.Id,
            PeriodYear = 2026,
            PeriodMonth = 10,
            VersionNumber = 1,
            Status = OwnerStatementVersionStatus.Published,
            Currency = "EUR",
            EntriesSha256 = new string('0', OwnerStatementVersion.HashLength),
            CreatedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            PublishedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.OwnerStatementVersions.Add(version);
        await db.SaveChangesAsync();

        var payout = new OwnerPayout
        {
            OrgId = host.Id,
            PropertyOwnerId = owner.Id,
            OwnerStatementVersionId = version.Id,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            PaidOn = new DateOnly(2026, 11, 5),
            Currency = "EUR",
            GrossAmount = 305m,
            WithholdingAmount = 5m,
            NetAmount = 300m,
            ConfirmedAt = new DateTime(2026, 11, 5, 0, 0, 0, DateTimeKind.Utc),
        };
        db.OwnerPayouts.Add(payout);
        var batch = new WireBatch
        {
            OrgId = host.Id,
            Currency = "EUR",
            DebitAccount = "IT60X0542811101000000123456",
            Status = WireBatchStatus.Generated,
            ExecutionDate = new DateOnly(2026, 11, 20),
        };
        db.WireBatches.Add(batch);
        await db.SaveChangesAsync();
        db.WireBatchPayouts.Add(new WireBatchPayout
        {
            OrgId = host.Id,
            WireBatchId = batch.Id,
            OwnerPayoutId = payout.Id,
            PropertyOwnerId = owner.Id,
            Amount = 300m,
            EndToEndId = WireBatchPayout.EndToEndIdOf(payout.Id),
        });
        db.OwnerLedgerEntries.AddRange(
            Entry(host.Id, owner.Id, property.Id, OwnerLedgerEntryType.BookingRevenue, OwnerLedgerSourceType.Booking, booking.Id, 500m, 10),
            Entry(host.Id, owner.Id, property.Id, OwnerLedgerEntryType.ChannelFee, OwnerLedgerSourceType.Booking, booking.Id, -75m, 10),
            Entry(host.Id, owner.Id, property.Id, OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.InterventionRequest, Guid.NewGuid(), -120m, 10),
            Entry(host.Id, owner.Id, null, OwnerLedgerEntryType.OwnerPayment, OwnerLedgerSourceType.OwnerPayout, payout.Id, -300m, 11),
            Entry(host.Id, owner.Id, null, OwnerLedgerEntryType.Withholding, OwnerLedgerSourceType.OwnerPayout, payout.Id, -5m, 11));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 14, 10, 0, 0, TimeSpan.Zero));
        var fiscal = new OwnerFiscalProfileService(db, clock, NullLogger<OwnerFiscalProfileService>.Instance);
        var service = new OwnerAccountingService(db, fiscal, clock, NullLogger<OwnerAccountingService>.Instance);

        var statement = await service.GetStatementAsync(host.Id, owner.Id, 2026, 10, OwnerStatementAudience.Owner);
        var schedule = await service.GetPayoutScheduleAsync(host.Id, null, null, null);
        var balances = await service.GetPropertyBalancesAsync(host.Id, owner.Id);

        Assert.Equal(OwnerNetStatus.Final, statement.Status);
        var section = Assert.Single(statement.Properties);
        var stay = Assert.Single(section.Bookings);
        Assert.Equal((OwnerPortalChannel.BookingCom, 425m, 3), (stay.Channel, stay.Net, stay.Nights));
        Assert.Equal(OwnerMonthlyLineKind.Intervention, Assert.Single(section.Expenses).Kind);
        Assert.Equal(3, section.Nights.Booked);
        var totals = Assert.Single(statement.Totals);
        Assert.Equal((305m, 5m), (totals.OwnerNet, totals.Withholding));
        var transfer = Assert.Single(statement.Transfers);
        Assert.Equal((OwnerTransferState.Scheduled, new DateOnly(2026, 11, 20)), (transfer.State, transfer.ExecutionDate));
        Assert.Equal([new OwnerMonthlyAmount("EUR", 300m)], statement.Saldo);

        var row = Assert.Single(schedule.Rows);
        Assert.True(row.Upcoming);
        Assert.Equal((2026, 10, "TEST Proprietario"), (row.StatementYear, row.StatementMonth, row.OwnerName));
        Assert.Equal(new OwnerPayoutScheduleTotals("EUR", 300m, 0m, 1, 0), Assert.Single(schedule.Totals));

        Assert.Equal(305m, Assert.Single(balances, b => b.PropertyId == property.Id).Balance);
        Assert.Equal(-305m, Assert.Single(balances, b => b.PropertyId is null).Balance);
    }

    private static OwnerLedgerEntry Entry(
        Guid orgId, Guid owner, Guid? property, OwnerLedgerEntryType type, OwnerLedgerSourceType source, Guid sourceId, decimal amount, int month) => new()
        {
            OrgId = orgId,
            PropertyOwnerId = owner,
            PropertyId = property,
            EntryType = type,
            SourceType = source,
            SourceId = sourceId,
            IdempotencyKey = $"test:{Guid.NewGuid():N}",
            ServiceDate = new DateOnly(2026, month, 12),
            RecognitionDate = new DateOnly(2026, month, 12),
            PeriodYear = 2026,
            PeriodMonth = month,
            SharePercent = 100m,
            OriginalCurrency = "EUR",
            SourceAmount = amount,
            OriginalAmount = amount,
            StatementCurrency = "EUR",
            Amount = amount,
            PostedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        };
}
