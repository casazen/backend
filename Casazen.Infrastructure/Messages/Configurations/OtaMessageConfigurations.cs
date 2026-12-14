using Casazen.Core.Entities.Enums;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

/// <summary>
/// The messages of the OTA conversations (E05/F01/US01/T01, ADR-032-R2, R3). The words are encrypted at rest through the Data Protection
/// converter of <c>EncryptedColumns</c> (purpose <c>Casazen.Message.Content</c>): the column holds the payload only, so it has no length and
/// its name says what it holds. A message of Octorate is one row of the organization (unique index on its Octorate id, where it has one); a
/// message CasaZen wrote is one row of its thread for a key of the sender's screen (unique index, where it has one).
/// </summary>
internal sealed class OtaMessageConfiguration : IEntityTypeConfiguration<OtaMessage>
{
    public void Configure(EntityTypeBuilder<OtaMessage> entity)
    {
        entity.HasOne<OtaMessageThread>()
            .WithMany()
            .HasForeignKey(m => m.ThreadId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(m => m.OrgId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.Property(m => m.Text).HasColumnName("TextEncrypted").IsRequired();

        // A message of Octorate, delivered twice (the webhook retries for two days, the reconciliation reads it again), is one row.
        entity.HasIndex(m => new { m.OrgId, m.OctorateMessageId })
            .IsUnique()
            .HasFilter("\"OctorateMessageId\" IS NOT NULL")
            .HasDatabaseName(OtaMessage.OrgOctorateMessageIndexName);

        // A retried send with the same key loses the race here (23505) and reads the first message.
        entity.HasIndex(m => new { m.ThreadId, m.IdempotencyKey })
            .IsUnique()
            .HasFilter("\"IdempotencyKey\" IS NOT NULL")
            .HasDatabaseName(OtaMessage.ThreadIdempotencyIndexName);

        entity.HasIndex(m => new { m.ThreadId, m.SentAt })
            .HasDatabaseName("IX_OtaMessages_ThreadId_SentAt");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_OtaMessages_Direction",
                $"\"Direction\" IN ({(int)OtaMessageDirection.Inbound}, {(int)OtaMessageDirection.Outbound})");
            t.HasCheckConstraint(
                "CK_OtaMessages_DeliveryState",
                $"\"DeliveryState\" IN ({(int)OtaMessageDeliveryState.Created}, {(int)OtaMessageDeliveryState.WaitingAuthorization}, "
                + $"{(int)OtaMessageDeliveryState.Sent}, {(int)OtaMessageDeliveryState.Error}, {(int)OtaMessageDeliveryState.ManualVerify})");
            t.HasCheckConstraint(
                "CK_OtaMessages_Origin",
                $"\"Origin\" IN ({(int)MessageOrigin.Guest}, {(int)MessageOrigin.Person}, {(int)MessageOrigin.Assistant}, {(int)MessageOrigin.Automation})");
        });
    }
}

/// <summary>
/// The checkpoints of the copy of the conversations of a listing (E05/F01/US01/T01, ADR-032): one row per organization and accommodation
/// (unique index). The connection it is read through is never deleted while the row exists (RESTRICT, like the mappings); the property lets
/// go (SET NULL) when it is removed.
/// </summary>
internal sealed class OtaMessageSyncStateConfiguration : IEntityTypeConfiguration<OtaMessageSyncState>
{
    public void Configure(EntityTypeBuilder<OtaMessageSyncState> entity)
    {
        entity.HasOne<OctorateConnection>()
            .WithMany()
            .HasForeignKey(s => s.ConnectionId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Property>()
            .WithMany()
            .HasForeignKey(s => s.PropertyId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(s => s.OrgId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasIndex(s => new { s.OrgId, s.OctorateAccommodationId })
            .IsUnique()
            .HasDatabaseName(OtaMessageSyncState.OrgAccommodationIndexName);
    }
}

/// <summary>
/// The copy of the OTA conversations (E05/F01/US01/T01, ADR-032-R1). One thread per Octorate thread and organization (unique index): two
/// deliveries of the same thread are one row. The property and the booking are optional and let go (SET NULL) when they are removed: the
/// thread stays with the organization, unassigned, because the copy of a conversation is not lost with a listing.
/// </summary>
internal sealed class OtaMessageThreadConfiguration : IEntityTypeConfiguration<OtaMessageThread>
{
    public void Configure(EntityTypeBuilder<OtaMessageThread> entity)
    {
        entity.HasOne(t => t.Property)
            .WithMany()
            .HasForeignKey(t => t.PropertyId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne(t => t.Booking)
            .WithMany()
            .HasForeignKey(t => t.BookingId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(t => t.OrgId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasIndex(t => new { t.OrgId, t.OctorateThreadId })
            .IsUnique()
            .HasDatabaseName(OtaMessageThread.OrgThreadIndexName);

        entity.HasIndex(t => new { t.OrgId, t.PropertyId, t.LastMessageAt })
            .HasDatabaseName("IX_OtaMessageThreads_OrgId_PropertyId_LastMessageAt");
        entity.HasIndex(t => new { t.OrgId, t.BookingId })
            .HasDatabaseName("IX_OtaMessageThreads_OrgId_BookingId");

        entity.HasIndex(t => new { t.OrgId, t.OctorateReservationId })
            .HasFilter("\"BookingId\" IS NULL AND \"OctorateReservationId\" IS NOT NULL")
            .HasDatabaseName("IX_OtaMessageThreads_OrgId_OctorateReservationId_Unlinked");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_OtaMessageThreads_ChannelSource",
                $"\"ChannelSource\" IN ({(int)OtaChannel.Airbnb}, {(int)OtaChannel.Booking}, {(int)OtaChannel.Vrbo}, {(int)OtaChannel.Expedia})");
            t.HasCheckConstraint(
                "CK_OtaMessageThreads_Kind",
                $"\"Kind\" IN ({(int)OtaThreadKind.Reservation}, {(int)OtaThreadKind.Request})");
            t.HasCheckConstraint(
                "CK_OtaMessageThreads_LastMessageDirection",
                $"\"LastMessageDirection\" IS NULL OR \"LastMessageDirection\" IN ({(int)OtaMessageDirection.Inbound}, {(int)OtaMessageDirection.Outbound})");
        });
    }
}
