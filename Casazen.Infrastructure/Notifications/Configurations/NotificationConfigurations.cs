using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class DeviceRegistrationConfiguration : IEntityTypeConfiguration<DeviceRegistration>
{
    public void Configure(EntityTypeBuilder<DeviceRegistration> entity)
    {
        entity.HasOne(d => d.Org)
            .WithMany()
            .HasForeignKey(d => d.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(d => new { d.UserId, d.DeviceId })
            .IsUnique()
            .HasDatabaseName("UIX_DeviceRegistrations_UserId_DeviceId");

        entity.HasIndex(d => d.UserId)
            .HasDatabaseName("IX_DeviceRegistrations_UserId");
    }
}

internal sealed class InAppNotificationConfiguration : IEntityTypeConfiguration<InAppNotification>
{
    public void Configure(EntityTypeBuilder<InAppNotification> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(n => n.OrgId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(n => n.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // Once per event and user: the job that writes them, retried by Hangfire or queued twice for the same event, loses
        // the race on this index (23505) and re-reads. The key is the one of the push of the event.
        entity.HasIndex(n => new { n.DeliveryKey, n.UserId })
            .IsUnique()
            .HasDatabaseName(InAppNotification.OncePerEventAndUserIndexName);

        entity.HasIndex(n => new { n.UserId, n.ReadAt, n.CreatedAt })
            .HasDatabaseName("IX_InAppNotifications_UserId_ReadAt_CreatedAt");

        entity.HasIndex(n => n.OrgId)
            .HasDatabaseName("IX_InAppNotifications_OrgId");

        entity.HasIndex(n => n.CreatedAt)
            .HasDatabaseName("IX_InAppNotifications_CreatedAt");
    }
}

internal sealed class PopupAlertConfiguration : IEntityTypeConfiguration<PopupAlert>
{
    public void Configure(EntityTypeBuilder<PopupAlert> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(a => a.OrgId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(a => a.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.Property(a => a.AlertType)
            .HasConversion<string>()
            .HasMaxLength(PopupAlert.AlertTypeMaxLength);

        entity.HasIndex(a => new { a.UserId, a.DismissedAt, a.RemindAt })
            .HasDatabaseName(PopupAlert.PendingIndexName);

        entity.HasIndex(a => a.RemindAt)
            .HasFilter("\"RemindAt\" IS NOT NULL AND \"DismissedAt\" IS NULL AND \"DeliveredAt\" IS NULL")
            .HasDatabaseName(PopupAlert.DueIndexName);
    }
}

internal sealed class UserNotificationPreferencesConfiguration : IEntityTypeConfiguration<UserNotificationPreferences>
{
    public void Configure(EntityTypeBuilder<UserNotificationPreferences> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(p => p.OrgId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(p => p.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // One row per user and org: the router that creates it for a first alert, run twice at the same moment, loses the race on this
        // index (23505) and reads the row the other one wrote. The defaults (22:00-08:00, legal alerts override) live in the entity, not in
        // the column: a column default would also replace a quiet end that the user set to midnight, the default of the type.
        entity.HasIndex(p => new { p.OrgId, p.UserId })
            .IsUnique()
            .HasDatabaseName(UserNotificationPreferences.OncePerUserIndexName);
    }
}

internal sealed class UserNotificationChannelSettingConfiguration : IEntityTypeConfiguration<UserNotificationChannelSetting>
{
    public void Configure(EntityTypeBuilder<UserNotificationChannelSetting> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(s => s.OrgId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.Property(s => s.EventType)
            .HasConversion<string>()
            .HasMaxLength(UserNotificationChannelSetting.EventTypeMaxLength);

        // One choice per user and kind of event: a save writes it or changes it, and a second save at the same moment loses the race on
        // this index (23505) and changes the row the other one wrote.
        entity.HasIndex(s => new { s.OrgId, s.UserId, s.EventType })
            .IsUnique()
            .HasDatabaseName(UserNotificationChannelSetting.OncePerUserAndEventIndexName);

        entity.HasIndex(s => new { s.OrgId, s.UserId });
    }
}

internal sealed class NotificationEmailSlotConfiguration : IEntityTypeConfiguration<NotificationEmailSlot>
{
    public void Configure(EntityTypeBuilder<NotificationEmailSlot> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(s => s.OrgId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // One slot per person and conversation: the claim of the second message at the same moment loses the race on this index (23505).
        entity.HasIndex(s => new { s.OrgId, s.UserId, s.ThreadKey })
            .IsUnique()
            .HasDatabaseName(NotificationEmailSlot.OncePerUserAndThreadIndexName);
    }
}
