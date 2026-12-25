using Casazen.Core.Agents.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Agents.Configurations;

public sealed class PortalConnectionConfiguration : IEntityTypeConfiguration<PortalConnection>
{
    public void Configure(EntityTypeBuilder<PortalConnection> builder)
    {
        builder.ToTable("PortalConnections");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.PortalKey).HasMaxLength(PortalConnection.PortalKeyMaxLength).IsRequired();
        builder.Property(c => c.Label).HasMaxLength(PortalConnection.LabelMaxLength).IsRequired();
        builder.Property(c => c.AccessKind).AsText();
        builder.Property(c => c.Status).AsText();
        builder.Property(c => c.HolderUserId).HasMaxLength(PortalConnection.UserIdMaxLength);
        builder.Property(c => c.ConsentTextVersion).HasMaxLength(PortalConnection.ConsentVersionMaxLength);
        builder.Property(c => c.LastErrorCode).HasMaxLength(PortalConnection.CodeMaxLength);
        builder.Property(c => c.CreatedByUserId).HasMaxLength(PortalConnection.UserIdMaxLength).IsRequired();
        builder.Property(c => c.RowVersion).IsRowVersion();
        builder.HasIndex(c => new { c.OrgId, c.PortalKey }).HasDatabaseName(PortalConnection.PortalIndexName);
        builder.HasIndex(c => c.NextNeededAt).HasFilter("\"NextNeededAt\" IS NOT NULL");
        builder.OwnedByOrg();
    }
}

public sealed class PortalAccessLogConfiguration : IEntityTypeConfiguration<PortalAccessLog>
{
    public void Configure(EntityTypeBuilder<PortalAccessLog> builder)
    {
        builder.ToTable("PortalAccessLogs");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.UserId).HasMaxLength(PortalAccessLog.UserIdMaxLength);
        builder.Property(l => l.Kind).AsText();
        builder.Property(l => l.Outcome).AsText();
        builder.Property(l => l.ReasonCode).HasMaxLength(PortalAccessLog.CodeMaxLength);
        builder.HasIndex(l => l.At);
        builder.HasIndex(l => new { l.ConnectionId, l.At }).HasDatabaseName(PortalAccessLog.ConnectionIndexName);
        builder.HasOne<PortalConnection>().WithMany().HasForeignKey(l => l.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(l => l.RunId).OnDelete(DeleteBehavior.SetNull);
        builder.OwnedByOrg();
    }
}

public sealed class PortalConsentRecordConfiguration : IEntityTypeConfiguration<PortalConsentRecord>
{
    public void Configure(EntityTypeBuilder<PortalConsentRecord> builder)
    {
        builder.ToTable("PortalConsentRecords");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.PortalKey).HasMaxLength(PortalConnection.PortalKeyMaxLength).IsRequired();
        builder.Property(r => r.AccessKind).AsText();
        builder.Property(r => r.UserId).HasMaxLength(PortalConnection.UserIdMaxLength).IsRequired();
        builder.Property(r => r.Act).AsText();
        builder.Property(r => r.TextVersion).HasMaxLength(PortalConnection.ConsentVersionMaxLength).IsRequired();
        builder.Property(r => r.EndedByUserId).HasMaxLength(PortalConnection.UserIdMaxLength);
        builder.HasIndex(r => r.At);
        builder.HasIndex(r => new { r.ConnectionId, r.UserId, r.At }).HasDatabaseName(PortalConsentRecord.PersonIndexName);
        builder.OwnedByOrg();
    }
}
