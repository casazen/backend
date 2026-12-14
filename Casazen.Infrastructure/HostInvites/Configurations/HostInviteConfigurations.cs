using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class HostInviteAuditEntryConfiguration : IEntityTypeConfiguration<HostInviteAuditEntry>
{
    public void Configure(EntityTypeBuilder<HostInviteAuditEntry> entity)
    {
        entity.HasIndex(e => new { e.ActorOrgId, e.OccurredAt })
            .HasDatabaseName("IX_HostInviteAuditEntries_ActorOrgId_OccurredAt");
        entity.HasIndex(e => e.InviteId)
            .HasDatabaseName("IX_HostInviteAuditEntries_InviteId");
    }
}

internal sealed class HostInviteRecordConfiguration : IEntityTypeConfiguration<HostInviteRecord>
{
    public void Configure(EntityTypeBuilder<HostInviteRecord> entity)
    {
        entity.HasIndex(i => i.TokenHash)
            .IsUnique()
            .HasDatabaseName("UIX_HostInviteRecords_TokenHash");

        entity.HasIndex(i => new { i.InvitedByUserId, i.Email })
            .HasDatabaseName("IX_HostInviteRecords_InvitedByUserId_Email");

        entity.HasIndex(i => i.UsedByUserId);

        entity.HasIndex(i => new { i.InvitedByOrgId, i.CreatedAt })
            .HasDatabaseName("IX_HostInviteRecords_InvitedByOrgId_CreatedAt");
    }
}
