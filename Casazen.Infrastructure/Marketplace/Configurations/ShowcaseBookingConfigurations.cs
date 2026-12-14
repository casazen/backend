using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class ShowcaseBookingHoldConfiguration : IEntityTypeConfiguration<ShowcaseBookingHold>
{
    public void Configure(EntityTypeBuilder<ShowcaseBookingHold> entity)
    {
        entity.HasOne(h => h.SupplierProfile)
            .WithMany()
            .HasForeignKey(h => h.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<ServiceRequest>()
            .WithMany()
            .HasForeignKey(h => h.ServiceRequestId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.Property(h => h.Payload).HasColumnName("PayloadEncrypted");

        // The same client request id is the same hold (idempotency); a code is unique among the supplier's holds.
        entity.HasIndex(h => new { h.OrgId, h.ClientRequestId })
            .IsUnique()
            .HasDatabaseName("UIX_ShowcaseBookingHolds_OrgId_ClientRequestId");
        entity.HasIndex(h => new { h.OrgId, h.PublicCode })
            .IsUnique()
            .HasDatabaseName("UIX_ShowcaseBookingHolds_OrgId_PublicCode");

        entity.HasIndex(h => new { h.OrgId, h.StartUtc }).HasDatabaseName("IX_ShowcaseBookingHolds_OrgId_StartUtc");
        entity.HasIndex(h => h.ExpiresAt).HasDatabaseName("IX_ShowcaseBookingHolds_ExpiresAt");
        entity.HasIndex(h => new { h.OrgId, h.EmailHash }).HasDatabaseName("IX_ShowcaseBookingHolds_OrgId_EmailHash");

        entity.HasIndex(h => h.StripePaymentIntentId)
            .IsUnique()
            .HasDatabaseName("UIX_ShowcaseBookingHolds_StripePaymentIntentId")
            .HasFilter("\"StripePaymentIntentId\" IS NOT NULL");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint("CK_ShowcaseBookingHolds_Interval", "\"StartUtc\" < \"EndUtc\"");
            t.HasCheckConstraint("CK_ShowcaseBookingHolds_Expiry", "\"ExpiresAt\" > \"CreatedAt\"");

            t.HasCheckConstraint(
                "CK_ShowcaseBookingHolds_Payment",
                "(\"StripePaymentIntentId\" IS NULL AND \"PaymentAmountCents\" IS NULL AND \"PaymentAuthorizedAt\" IS NULL) "
                + "OR (\"StripePaymentIntentId\" IS NOT NULL AND \"PaymentAmountCents\" > 0)");
        });
    }
}

internal sealed class ShowcaseInquiryConfiguration : IEntityTypeConfiguration<ShowcaseInquiry>
{
    public void Configure(EntityTypeBuilder<ShowcaseInquiry> entity)
    {
        entity.HasOne(i => i.SupplierProfile)
            .WithMany()
            .HasForeignKey(i => i.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<ServiceRequest>()
            .WithMany()
            .HasForeignKey(i => i.ServiceRequestId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.Property(i => i.Payload).HasColumnName("PayloadEncrypted");

        // The same client request id is the same inquiry (idempotency).
        entity.HasIndex(i => new { i.OrgId, i.ClientRequestId })
            .IsUnique()
            .HasDatabaseName("UIX_ShowcaseInquiries_OrgId_ClientRequestId");

        entity.HasIndex(i => i.ExpiresAt).HasDatabaseName("IX_ShowcaseInquiries_ExpiresAt");
        entity.HasIndex(i => new { i.OrgId, i.EmailHash }).HasDatabaseName("IX_ShowcaseInquiries_OrgId_EmailHash");

        entity.ToTable(t => t.HasCheckConstraint("CK_ShowcaseInquiries_Expiry", "\"ExpiresAt\" > \"CreatedAt\""));
    }
}
