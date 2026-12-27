using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Pricing.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Property = Casazen.Core.Entities.Property;

namespace Casazen.Infrastructure.Pricing.Configurations;

public sealed class OrgRevenueStrategyConfiguration : IEntityTypeConfiguration<OrgRevenueStrategy>
{
    private const int PriorityMaxLength = 16;

    public void Configure(EntityTypeBuilder<OrgRevenueStrategy> builder)
    {
        builder.Property(s => s.OrgId).ValueGeneratedNever();
        builder.HasOne(s => s.Org).WithOne().HasForeignKey<OrgRevenueStrategy>(s => s.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(s => s.Priority).HasConversion<string>().HasMaxLength(PriorityMaxLength);
        builder.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_OrgRevenueStrategies_TargetOccupancyPercent",
                Between("TargetOccupancyPercent", OrgRevenueStrategy.TargetOccupancyLowest, OrgRevenueStrategy.TargetOccupancyHighest));
            t.HasCheckConstraint(
                "CK_OrgRevenueStrategies_LastMinuteDays",
                Between("LastMinuteDays", OrgRevenueStrategy.LastMinuteDaysLowest, OrgRevenueStrategy.LastMinuteDaysHighest));
            t.HasCheckConstraint(
                "CK_OrgRevenueStrategies_MaxDropPercent",
                Between("MaxDropPercent", OrgRevenueStrategy.MaxDropLowest, OrgRevenueStrategy.MaxDropHighest));
            t.HasCheckConstraint(
                "CK_OrgRevenueStrategies_MaxRaisePercent",
                Between("MaxRaisePercent", OrgRevenueStrategy.MaxRaiseLowest, OrgRevenueStrategy.MaxRaiseHighest));
            t.HasCheckConstraint(
                "CK_OrgRevenueStrategies_MinNights",
                Between("MinNightsAtLeast", OrgRevenueStrategy.MinNightsLowest, OrgRevenueStrategy.MinNightsHighest)
                + " AND " + Between("MinNightsAtMost", OrgRevenueStrategy.MinNightsLowest, OrgRevenueStrategy.MinNightsHighest)
                + " AND (\"MinNightsAtLeast\" IS NULL OR \"MinNightsAtMost\" IS NULL OR \"MinNightsAtMost\" >= \"MinNightsAtLeast\")");
        });
    }

    private static string Between(string column, int lowest, int highest) =>
        string.Create(CultureInfo.InvariantCulture, $"(\"{column}\" IS NULL OR \"{column}\" BETWEEN {lowest} AND {highest})");
}

public sealed class PropertyRevenueLimitConfiguration : IEntityTypeConfiguration<PropertyRevenueLimit>
{
    public void Configure(EntityTypeBuilder<PropertyRevenueLimit> builder)
    {
        builder.HasOne<Property>().WithMany().HasForeignKey(l => l.PropertyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Org>().WithMany().HasForeignKey(l => l.OrgId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(l => l.PropertyId).IsUnique().HasDatabaseName(PropertyRevenueLimit.PropertyIndexName);
        builder.HasIndex(l => l.OrgId);
        builder.ToTable(t => t.HasCheckConstraint("CK_PropertyRevenueLimits_Prices", PricesCheck()));
    }

    private static string PricesCheck()
    {
        var lowest = PropertyRevenueLimit.PriceLowest.ToString(CultureInfo.InvariantCulture);
        var highest = PropertyRevenueLimit.PriceHighest.ToString(CultureInfo.InvariantCulture);

        return $"(\"PriceFloor\" IS NULL OR (\"PriceFloor\" >= {lowest} AND \"PriceFloor\" <= {highest})) "
            + $"AND (\"PriceCeiling\" IS NULL OR (\"PriceCeiling\" >= {lowest} AND \"PriceCeiling\" <= {highest})) "
            + "AND (\"PriceFloor\" IS NULL OR \"PriceCeiling\" IS NULL OR \"PriceCeiling\" >= \"PriceFloor\")";
    }
}

public sealed class RevenuePeriodConfiguration : IEntityTypeConfiguration<RevenuePeriod>
{
    private const int DemandMaxLength = 8;

    public void Configure(EntityTypeBuilder<RevenuePeriod> builder)
    {
        builder.HasOne<Org>().WithMany().HasForeignKey(p => p.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Properties).WithOne().HasForeignKey(l => l.PeriodId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(p => p.Demand).HasConversion<string>().HasMaxLength(DemandMaxLength);
        builder.HasIndex(p => new { p.OrgId, p.FromDate });
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_RevenuePeriods_Dates",
            string.Create(CultureInfo.InvariantCulture, $"\"ToDate\" >= \"FromDate\" AND \"ToDate\" - \"FromDate\" < {RevenuePeriod.MaxDays}")));
    }
}

public sealed class RevenuePeriodPropertyConfiguration : IEntityTypeConfiguration<RevenuePeriodProperty>
{
    public void Configure(EntityTypeBuilder<RevenuePeriodProperty> builder)
    {
        builder.HasKey(l => new { l.PeriodId, l.PropertyId });
        builder.HasOne<Property>().WithMany().HasForeignKey(l => l.PropertyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Org>().WithMany().HasForeignKey(l => l.OrgId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(l => l.PropertyId);
        builder.HasIndex(l => l.OrgId);
    }
}
