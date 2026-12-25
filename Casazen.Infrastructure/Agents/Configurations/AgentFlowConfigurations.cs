using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Agents.Configurations;

internal static class AgentColumns
{
    public const int EnumMaxLength = 30;

    public static PropertyBuilder<TEnum> AsText<TEnum>(this PropertyBuilder<TEnum> property)
        where TEnum : struct, Enum =>
        property.HasConversion<string>().HasMaxLength(EnumMaxLength);

    public static PropertyBuilder<TEnum?> AsText<TEnum>(this PropertyBuilder<TEnum?> property)
        where TEnum : struct, Enum =>
        property.HasConversion<string>().HasMaxLength(EnumMaxLength);

    public static void OwnedByOrg<TEntity>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class =>
        builder.HasOne<Org>().WithMany().HasForeignKey("OrgId").OnDelete(DeleteBehavior.Cascade);

    public static void OwnedByFlow<TEntity>(this EntityTypeBuilder<TEntity> builder, string foreignKey = "FlowId")
        where TEntity : class =>
        builder.HasOne<AgentFlow>().WithMany().HasForeignKey(foreignKey).OnDelete(DeleteBehavior.Cascade);
}

public sealed class AgentFlowConfiguration : IEntityTypeConfiguration<AgentFlow>
{
    public void Configure(EntityTypeBuilder<AgentFlow> builder)
    {
        builder.ToTable("AgentFlows");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Name).HasMaxLength(AgentFlow.NameMaxLength).IsRequired();
        builder.Property(f => f.NormalizedName).HasMaxLength(AgentFlow.NameMaxLength).IsRequired();
        builder.Property(f => f.Status).AsText();
        builder.Property(f => f.Autonomy).AsText();
        builder.Property(f => f.AttentionCode).HasMaxLength(AgentFlow.CodeMaxLength);
        builder.Property(f => f.MaxAmount).HasPrecision(18, 2);
        builder.Property(f => f.CreatedByUserId).HasMaxLength(AgentFlow.UserIdMaxLength).IsRequired();
        builder.Property(f => f.OwnerUserId).HasMaxLength(AgentFlow.UserIdMaxLength).IsRequired();
        builder.Property(f => f.BuiltinKey).HasMaxLength(AgentFlow.CodeMaxLength);
        builder.Property(f => f.RowVersion).IsRowVersion();
        builder.HasIndex(f => new { f.OrgId, f.NormalizedName }).IsUnique().HasFilter("\"DeletedAt\" IS NULL").HasDatabaseName(AgentFlow.NameIndexName);
        builder.HasIndex(f => new { f.OrgId, f.RoutineId }).IsUnique().HasFilter("\"RoutineId\" IS NOT NULL AND \"DeletedAt\" IS NULL")
            .HasDatabaseName("UIX_AgentFlows_OrgId_RoutineId");
        builder.HasIndex(f => new { f.OrgId, f.OwnerUserId });
        builder.HasOne<Routine>().WithMany().HasForeignKey(f => f.RoutineId).OnDelete(DeleteBehavior.SetNull);
        builder.OwnedByOrg();
    }
}

public sealed class AgentFlowVersionConfiguration : IEntityTypeConfiguration<AgentFlowVersion>
{
    public void Configure(EntityTypeBuilder<AgentFlowVersion> builder)
    {
        builder.ToTable("AgentFlowVersions");
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Goal).HasColumnName("GoalEncrypted").IsRequired();
        builder.Property(v => v.DefinitionJson).HasColumnName("DefinitionEncrypted").IsRequired();
        builder.Property(v => v.Author).AsText();
        builder.Property(v => v.AuthorUserId).HasMaxLength(AgentFlow.UserIdMaxLength);
        builder.Property(v => v.Reason).HasColumnName("ReasonEncrypted").IsRequired();
        builder.HasIndex(v => new { v.FlowId, v.Number }).IsUnique().HasDatabaseName(AgentFlowVersion.NumberIndexName);
        builder.HasIndex(v => v.OrgId);
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}

public sealed class AgentScriptConfiguration : IEntityTypeConfiguration<AgentScript>
{
    public void Configure(EntityTypeBuilder<AgentScript> builder)
    {
        builder.ToTable("AgentScripts");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.StepKey).HasMaxLength(AgentScript.StepKeyMaxLength).IsRequired();
        builder.Property(s => s.Code).HasColumnName("CodeEncrypted").IsRequired();
        builder.Property(s => s.Explanation).HasColumnName("ExplanationEncrypted").IsRequired();
        builder.Property(s => s.Hash).HasMaxLength(AgentScript.HashLength).IsRequired();
        builder.HasIndex(s => new { s.FlowVersionId, s.StepKey }).IsUnique().HasDatabaseName(AgentScript.StepIndexName);
        builder.HasIndex(s => s.OrgId);
        builder.HasOne<AgentFlowVersion>().WithMany().HasForeignKey(s => s.FlowVersionId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentFlowDependencyConfiguration : IEntityTypeConfiguration<AgentFlowDependency>
{
    public void Configure(EntityTypeBuilder<AgentFlowDependency> builder)
    {
        builder.ToTable("AgentFlowDependencies");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.FunctionName).HasMaxLength(AgentFlowDependency.FunctionNameMaxLength).IsRequired();
        builder.HasIndex(d => new { d.FunctionName, d.FunctionVersion }).HasDatabaseName(AgentFlowDependency.FunctionIndexName);
        builder.HasIndex(d => new { d.FlowVersionId, d.FunctionName }).IsUnique();
        builder.HasIndex(d => d.OrgId);
        builder.OwnedByFlow();
        builder.HasOne<AgentFlowVersion>().WithMany().HasForeignKey(d => d.FlowVersionId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentWebhookTargetConfiguration : IEntityTypeConfiguration<AgentWebhookTarget>
{
    public void Configure(EntityTypeBuilder<AgentWebhookTarget> builder)
    {
        builder.ToTable("AgentWebhookTargets");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Key).HasMaxLength(AgentWebhookTarget.KeyMaxLength).IsRequired();
        builder.Property(t => t.Host).HasMaxLength(AgentWebhookTarget.HostMaxLength).IsRequired();
        builder.Property(t => t.Url).HasColumnName("UrlEncrypted").IsRequired();
        builder.Property(t => t.Secret).HasColumnName("SecretEncrypted").IsRequired();
        builder.Property(t => t.Status).AsText();
        builder.Property(t => t.CreatedByUserId).HasMaxLength(AgentFlow.UserIdMaxLength).IsRequired();
        builder.Property(t => t.ConfirmedByUserId).HasMaxLength(AgentFlow.UserIdMaxLength);
        builder.Property(t => t.GuestsConfirmedByUserId).HasMaxLength(AgentFlow.UserIdMaxLength);
        builder.HasIndex(t => new { t.OrgId, t.Key }).IsUnique().HasFilter("\"RevokedAt\" IS NULL").HasDatabaseName(AgentWebhookTarget.KeyIndexName);
        builder.OwnedByOrg();
    }
}

public sealed class AgentTriggerConfiguration : IEntityTypeConfiguration<AgentTrigger>
{
    public void Configure(EntityTypeBuilder<AgentTrigger> builder)
    {
        builder.ToTable("AgentTriggers");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Kind).AsText();
        builder.Property(t => t.EventType).HasMaxLength(AgentTrigger.EventMaxLength);
        builder.Property(t => t.PublicKey).HasMaxLength(AgentTrigger.PublicKeyMaxLength);
        builder.Property(t => t.Secret).HasColumnName("SecretEncrypted");
        builder.HasIndex(t => t.PublicKey).IsUnique().HasFilter("\"PublicKey\" IS NOT NULL").HasDatabaseName(AgentTrigger.PublicKeyIndexName);
        builder.HasIndex(t => new { t.OrgId, t.EventType });
        builder.HasIndex(t => t.NextFireAt).HasFilter("\"NextFireAt\" IS NOT NULL");
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}

public sealed class AgentFlowNoticeConfiguration : IEntityTypeConfiguration<AgentFlowNotice>
{
    public void Configure(EntityTypeBuilder<AgentFlowNotice> builder)
    {
        builder.ToTable("AgentFlowNotices");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.ItemsJson).HasColumnName("ItemsEncrypted").IsRequired();
        builder.Property(n => n.UserId).HasMaxLength(AgentFlowNotice.UserIdMaxLength).IsRequired();
        builder.Property(n => n.Status).AsText();
        builder.HasIndex(n => new { n.OrgId, n.UserId, n.SeenAt }).HasDatabaseName(AgentFlowNotice.UserIndexName);
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}

public sealed class AgentOrgSettingsConfiguration : IEntityTypeConfiguration<AgentOrgSettings>
{
    public void Configure(EntityTypeBuilder<AgentOrgSettings> builder)
    {
        builder.ToTable("AgentOrgSettings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.DefaultAutonomy).AsText();
        builder.Property(s => s.DefaultMaxAmount).HasPrecision(18, 2);
        builder.Property(s => s.UpdatedByUserId).HasMaxLength(AgentOrgSettings.UserIdMaxLength);
        builder.HasIndex(s => s.OrgId).IsUnique().HasDatabaseName(AgentOrgSettings.OrgIndexName);
        builder.OwnedByOrg();
    }
}

public sealed class AgentRequestConfiguration : IEntityTypeConfiguration<AgentRequest>
{
    public void Configure(EntityTypeBuilder<AgentRequest> builder)
    {
        builder.ToTable("AgentRequests");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.UserId).HasMaxLength(AgentRequest.UserIdMaxLength).IsRequired();
        builder.Property(r => r.Text).HasColumnName("TextEncrypted").IsRequired();
        builder.Property(r => r.StateJson).HasColumnName("StateEncrypted").IsRequired();
        builder.Property(r => r.Status).AsText();
        builder.Property(r => r.RowVersion).IsRowVersion();
        builder.HasIndex(r => new { r.OrgId, r.UserId, r.CreatedAt }).HasDatabaseName(AgentRequest.UserIndexName);
        builder.HasIndex(r => r.ExpiresAt);
        builder.HasOne<AgentFlow>().WithMany().HasForeignKey(r => r.FlowId).OnDelete(DeleteBehavior.SetNull);
        builder.OwnedByOrg();
    }
}
