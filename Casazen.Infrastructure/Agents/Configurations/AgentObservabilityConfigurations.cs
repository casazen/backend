using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Agents.Configurations;

public sealed class AgentCallConfiguration : IEntityTypeConfiguration<AgentCall>
{
    public void Configure(EntityTypeBuilder<AgentCall> builder)
    {
        builder.ToTable("AgentCalls");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Kind).AsText();
        builder.Property(c => c.Tool).HasMaxLength(AgentCall.NameMaxLength);
        builder.Property(c => c.Provider).HasMaxLength(AgentCall.NameMaxLength);
        builder.Property(c => c.Model).HasMaxLength(AgentCall.NameMaxLength);
        builder.Property(c => c.Outcome).AsText();
        builder.Property(c => c.ReasonCode).HasMaxLength(AgentCall.CodeMaxLength);
        builder.HasIndex(c => new { c.Kind, c.At });
        builder.HasIndex(c => c.At);
        builder.HasIndex(c => new { c.OrgId, c.At });
        builder.OwnedByOrg();
    }
}

public sealed class AgentAlertConfiguration : IEntityTypeConfiguration<AgentAlert>
{
    public void Configure(EntityTypeBuilder<AgentAlert> builder)
    {
        builder.ToTable("AgentAlerts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Kind).AsText();
        builder.HasIndex(a => a.Kind).IsUnique().HasFilter("\"ClosedAt\" IS NULL").HasDatabaseName(AgentAlert.OpenIndexName);
        builder.HasIndex(a => a.OpenedAt);
    }
}

public sealed class AgentEvaluationConfiguration : IEntityTypeConfiguration<AgentEvaluation>
{
    public void Configure(EntityTypeBuilder<AgentEvaluation> builder)
    {
        builder.ToTable("AgentEvaluations");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Set).AsText();
        builder.Property(e => e.Status).AsText();
        builder.Property(e => e.ReasonCode).HasMaxLength(AgentEvaluation.CodeMaxLength);
        builder.Property(e => e.StartCode).HasMaxLength(AgentEvaluation.StartCodeMaxLength);
        builder.Property(e => e.RequestedByUserId).HasMaxLength(AgentEvaluation.UserIdMaxLength);
        builder.Property(e => e.Provider).HasMaxLength(AgentEvaluation.NameMaxLength);
        builder.Property(e => e.Model).HasMaxLength(AgentEvaluation.NameMaxLength);
        builder.Property(e => e.Selection).HasMaxLength(AgentEvaluationSelection.MaxLength);
        builder.Ignore(e => e.IsActive);
        builder.Ignore(e => e.Schema);

        // One index on a constant: whatever the instances, one round at a time.
        builder.Property<bool>(OneAtATime).HasComputedColumnSql("true", stored: true);
        builder.HasIndex(OneAtATime).IsUnique().HasFilter("\"Status\" IN ('Queued', 'Running')").HasDatabaseName(AgentEvaluation.ActiveIndexName);
        builder.HasIndex(e => e.StartCode).IsUnique().HasFilter("\"StartCode\" IS NOT NULL").HasDatabaseName(AgentEvaluation.StartCodeIndexName);
        builder.HasIndex(e => e.CreatedAt);
    }

    private const string OneAtATime = "OneAtATime";
}

public sealed class AgentEvaluationResultConfiguration : IEntityTypeConfiguration<AgentEvaluationResult>
{
    public void Configure(EntityTypeBuilder<AgentEvaluationResult> builder)
    {
        builder.ToTable("AgentEvaluationResults");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Key).HasMaxLength(AgentEvaluationResult.KeyMaxLength).IsRequired();
        builder.Property(r => r.Specialist).HasMaxLength(AgentRun.SpecialistMaxLength).IsRequired();
        builder.Property(r => r.Expected).HasMaxLength(AgentEvaluationResult.CodeMaxLength).IsRequired();
        builder.Property(r => r.Actual).HasMaxLength(AgentEvaluationResult.CodeMaxLength).IsRequired();
        builder.Property(r => r.ErrorCode).HasMaxLength(AgentEvaluationResult.CodeMaxLength);
        builder.Property(r => r.Area).HasMaxLength(AgentEvaluationResult.FamilyMaxLength);
        builder.Property(r => r.Family).HasMaxLength(AgentEvaluationResult.FamilyMaxLength);
        builder.Property(r => r.Kind).HasMaxLength(AgentEvaluationResult.CodeMaxLength);
        builder.Property(r => r.Cause).HasMaxLength(AgentEvaluationResult.CodeMaxLength);
        builder.Property(r => r.Why).HasMaxLength(AgentEvaluationResult.WhyMaxLength);
        builder.Property(r => r.Answer).HasColumnType("jsonb");
        builder.Property(r => r.Attempts).HasColumnType("jsonb");
        builder.Property(r => r.Ready).HasMaxLength(AgentEvaluationResult.CodeMaxLength);
        builder.Property(r => r.ReadyUse).HasMaxLength(AgentEvaluationResult.CodeMaxLength);
        builder.Property(r => r.Repetition).HasDefaultValue(1);
        builder.HasIndex(r => new { r.EvaluationId, r.Number }).IsUnique().HasDatabaseName(AgentEvaluationResult.NumberIndexName);
        builder.HasOne<AgentEvaluation>().WithMany().HasForeignKey(r => r.EvaluationId).OnDelete(DeleteBehavior.Cascade);
    }
}
