using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal static class WhatsAppConfiguration
{
    internal static void Configure(ModelBuilder model)
    {
        var number = model.Entity<WhatsAppNumberConnection>();
        number.HasKey(n => n.PhoneNumberId);
        number.Property(n => n.PhoneNumberId).HasMaxLength(32);
        number.HasOne<Org>().WithMany().HasForeignKey(n => n.OrgId).OnDelete(DeleteBehavior.Cascade);
        number.Property(n => n.Revision).IsConcurrencyToken();

        var thread = model.Entity<WhatsAppThread>();
        thread.Property(t => t.ContactHash).HasMaxLength(64);
        thread.Property(t => t.DisplayName).HasMaxLength(100);
        thread.Property(t => t.PhoneNumberId).HasMaxLength(32);
        thread.HasIndex(t => new { t.OrgId, t.PhoneNumberId, t.ContactHash }).IsUnique();
        thread.HasIndex(t => new { t.OrgId, t.LastMessageAt });
        thread.HasOne<Org>().WithMany().HasForeignKey(t => t.OrgId).OnDelete(DeleteBehavior.Cascade);

        var link = model.Entity<WhatsAppThreadLink>();
        link.ToTable(t => t.HasCheckConstraint("CK_WhatsAppThreadLinks_Target",
            """num_nonnulls("GuestId", "BookingId", "SupplierId", "LeadId") = 1"""));
        link.HasOne<WhatsAppThread>().WithMany().HasForeignKey(l => l.ThreadId).OnDelete(DeleteBehavior.Cascade);
        link.HasOne<Guest>().WithMany().HasForeignKey(l => l.GuestId).OnDelete(DeleteBehavior.Cascade);
        link.HasIndex(l => new { l.ThreadId, l.GuestId }).IsUnique();
        link.HasOne<Booking>().WithMany().HasForeignKey(l => l.BookingId).OnDelete(DeleteBehavior.Cascade);
        link.HasIndex(l => new { l.ThreadId, l.BookingId }).IsUnique();
        link.HasOne<SupplierProfile>().WithMany().HasForeignKey(l => l.SupplierId).OnDelete(DeleteBehavior.Cascade);
        link.HasIndex(l => new { l.ThreadId, l.SupplierId }).IsUnique();
        link.HasOne<GuestContact>().WithMany().HasForeignKey(l => l.LeadId).OnDelete(DeleteBehavior.Cascade);
        link.HasIndex(l => new { l.ThreadId, l.LeadId }).IsUnique();

        var message = model.Entity<WhatsAppMessage>();
        message.Property(m => m.ProviderKey).HasMaxLength(64);
        message.HasIndex(m => new { m.ThreadId, m.Direction, m.ProviderKey }).IsUnique();
        message.Property(m => m.IdempotencyKey).HasMaxLength(64);
        message.HasIndex(m => new { m.ThreadId, m.Direction, m.IdempotencyKey }).IsUnique();
        message.HasIndex(m => new { m.ThreadId, m.SentAt });
        message.Property(m => m.MediaId).HasMaxLength(128);
        message.Property(m => m.MediaKind).HasMaxLength(16);
        message.Property(m => m.MediaMimeType).HasMaxLength(128);
        message.Property(m => m.MediaFileName).HasMaxLength(255);
        message.Property(m => m.MediaStorageKey).HasMaxLength(256);
        thread.HasMany(t => t.Messages).WithOne().HasForeignKey(m => m.ThreadId).OnDelete(DeleteBehavior.Cascade);
    }
}
