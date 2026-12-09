using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class PropertySettlementRuleConfiguration : IEntityTypeConfiguration<PropertySettlementRule>
{
    public void Configure(EntityTypeBuilder<PropertySettlementRule> entity)
    {
        entity.HasOne<Property>().WithMany().HasForeignKey(r => r.PropertyId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(r => new { r.OrgId, r.PropertyId });
        entity.ToTable(table =>
        {
            table.HasCheckConstraint("CK_PropertySettlementRules_Percent", "\"ManagerPercent\" >= 0 AND \"ManagerPercent\" <= 100");
            table.HasCheckConstraint("CK_PropertySettlementRules_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
        });
    }
}

internal sealed class PropertyBookingRevenueItemConfiguration : IEntityTypeConfiguration<PropertyBookingRevenueItem>
{
    public void Configure(EntityTypeBuilder<PropertyBookingRevenueItem> entity)
    {
        entity.HasOne<Property>().WithMany().HasForeignKey(r => r.PropertyId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(r => new { r.OrgId, r.PropertyId });
        entity.ToTable(table =>
        {
            table.HasCheckConstraint("CK_PropertyBookingRevenueItems_Amount", "\"Amount\" >= 0");
            table.HasCheckConstraint("CK_PropertyBookingRevenueItems_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
        });
    }
}

internal sealed class OwnerPercentChargeConfiguration : IEntityTypeConfiguration<OwnerPercentCharge>
{
    public void Configure(EntityTypeBuilder<OwnerPercentCharge> entity)
    {
        entity.HasOne<Property>().WithMany().HasForeignKey(r => r.PropertyId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(r => new { r.OrgId, r.PropertyId });
        entity.ToTable(table =>
        {
            table.HasCheckConstraint("CK_OwnerPercentCharges_Percent", "\"Percent\" >= 0 AND \"Percent\" <= 100");
            table.HasCheckConstraint("CK_OwnerPercentCharges_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
        });
    }
}

internal sealed class PropertyChannelCommissionConfiguration : IEntityTypeConfiguration<PropertyChannelCommission>
{
    public void Configure(EntityTypeBuilder<PropertyChannelCommission> entity)
    {
        entity.HasOne<Property>().WithMany().HasForeignKey(r => r.PropertyId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(r => new { r.OrgId, r.PropertyId, r.Channel, r.ValidFrom }).IsUnique();
        entity.ToTable(table =>
        {
            table.HasCheckConstraint("CK_PropertyChannelCommissions_Percent", "\"Percent\" >= 0 AND \"Percent\" <= 100");
            table.HasCheckConstraint("CK_PropertyChannelCommissions_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
        });
    }
}
