using Casazen.Core.Dashboard.Entities;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Dashboard.Configurations;

internal sealed class ReportEmailSubscriptionConfiguration : IEntityTypeConfiguration<ReportEmailSubscription>
{
    public void Configure(EntityTypeBuilder<ReportEmailSubscription> entity)
    {
        entity.ToTable("ReportEmailSubscriptions");
        entity.HasOne<Org>().WithMany().HasForeignKey(s => s.OrgId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>().WithMany().HasForeignKey(s => s.RecipientUserId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(s => new { s.OrgId, s.UserId }).IsUnique().HasDatabaseName(ReportEmailSubscription.PersonIndexName);
    }
}

internal sealed class ReportEmailDeliveryConfiguration : IEntityTypeConfiguration<ReportEmailDelivery>
{
    public void Configure(EntityTypeBuilder<ReportEmailDelivery> entity)
    {
        entity.ToTable("ReportEmailDeliveries");
        entity.HasOne<Org>().WithMany().HasForeignKey(d => d.OrgId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<ReportEmailSubscription>().WithMany().HasForeignKey(d => d.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(d => new { d.SubscriptionId, d.PeriodStart, d.PeriodEnd }).IsUnique().HasDatabaseName(ReportEmailDelivery.PeriodIndexName);
    }
}
