using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class ConcordatoFacileGiftConfiguration : IEntityTypeConfiguration<ConcordatoFacileGift>
{
    public void Configure(EntityTypeBuilder<ConcordatoFacileGift> entity)
    {
        entity.HasOne(g => g.Org)
            .WithMany()
            .HasForeignKey(g => g.OrgId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasOne(g => g.ConsumedForLease)
            .WithMany()
            .HasForeignKey(g => g.ConsumedForLeaseId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasIndex(g => g.OrgId).IsUnique();
    }
}

internal sealed class ConcordatoFacilePurchaseConfiguration : IEntityTypeConfiguration<ConcordatoFacilePurchase>
{
    public void Configure(EntityTypeBuilder<ConcordatoFacilePurchase> entity)
    {
        entity.HasOne(p => p.Org)
            .WithMany()
            .HasForeignKey(p => p.OrgId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasOne(p => p.LeaseContract)
            .WithMany()
            .HasForeignKey(p => p.LeaseContractId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasIndex(p => new { p.OrgId, p.LeaseContractId });
        entity.HasIndex(p => p.StripePaymentIntentId);
    }
}
