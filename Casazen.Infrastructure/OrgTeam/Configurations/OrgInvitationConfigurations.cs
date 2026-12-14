using Casazen.Core.Entities.Enums;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class OrgInvitationConfiguration : IEntityTypeConfiguration<OrgInvitation>
{
    public void Configure(EntityTypeBuilder<OrgInvitation> entity)
    {
        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(i => i.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(i => i.TokenHash)
            .IsUnique()
            .HasDatabaseName("UIX_OrgInvitations_TokenHash");

        // At most one pending invitation per org and email: two parallel invitations of the same person race on this
        // (the loser gets 23505, answered as 409). Filter on Status = Pending (1), which is explicit and never reused.
        entity.HasIndex(i => new { i.OrgId, i.Email })
            .IsUnique()
            .HasFilter($"\"Status\" = {(int)OrgInvitationStatus.Pending}")
            .HasDatabaseName("UIX_OrgInvitations_OrgId_Email_Pending");

        entity.HasIndex(i => new { i.OrgId, i.Status })
            .HasDatabaseName("IX_OrgInvitations_OrgId_Status");

        entity.HasIndex(i => new { i.Status, i.ExpiresAt })
            .HasDatabaseName("IX_OrgInvitations_Status_ExpiresAt");

        entity.Property(i => i.SendLog).HasDefaultValueSql("'{}'");
    }
}

internal sealed class OrgInvitationPropertyConfiguration : IEntityTypeConfiguration<OrgInvitationProperty>
{
    public void Configure(EntityTypeBuilder<OrgInvitationProperty> entity)
    {
        entity.HasOne<OrgInvitation>()
            .WithMany()
            .HasForeignKey(p => p.InvitationId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<Org>()
            .WithMany()
            .HasForeignKey(p => p.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<Property>()
            .WithMany()
            .HasForeignKey(p => p.PropertyId)
            .OnDelete(DeleteBehavior.Cascade);

        // A property is carried once by an invitation: the second one of the same pair loses the race on this index (23505).
        // It also serves the read of the properties of one invitation (and the tenant filter on top of it).
        entity.HasIndex(p => new { p.InvitationId, p.PropertyId })
            .IsUnique()
            .HasDatabaseName("UIX_OrgInvitationProperties_InvitationId_PropertyId");

        entity.HasIndex(p => p.PropertyId)
            .HasDatabaseName("IX_OrgInvitationProperties_PropertyId");
    }
}
