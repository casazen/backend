using Casazen.Core.Agents.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Agents.Configurations;

public sealed class AgentRunConfiguration : IEntityTypeConfiguration<AgentRun>
{
    public void Configure(EntityTypeBuilder<AgentRun> builder)
    {
        builder.ToTable("AgentRuns");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.SubjectType).HasMaxLength(AgentRun.SubjectTypeMaxLength).IsRequired();
        builder.Property(r => r.Status).AsText();
        builder.Property(r => r.StatusCode).HasMaxLength(AgentRun.CodeMaxLength);
        builder.Property(r => r.TriggerKind).AsText();
        builder.Property(r => r.TriggerKey).HasMaxLength(AgentRun.TriggerKeyMaxLength).IsRequired();
        builder.Property(r => r.OwnerUserId).HasMaxLength(AgentRun.UserIdMaxLength).IsRequired();
        builder.Property(r => r.TakenOverByUserId).HasMaxLength(AgentRun.UserIdMaxLength);
        builder.Property(r => r.StateJson).HasColumnName("StateEncrypted").IsRequired();
        builder.Property(r => r.Specialist).HasMaxLength(AgentRun.SpecialistMaxLength);
        builder.Property(r => r.TraceParent).HasMaxLength(AgentRun.TraceParentLength);
        builder.Property(r => r.RowVersion).IsRowVersion();
        builder.Ignore(r => r.IsActive);
        builder.HasIndex(r => new { r.FlowId, r.SubjectType, r.SubjectId }).IsUnique()
            .HasFilter("\"Status\" IN ('Running', 'Waiting', 'WaitingPerson')").HasDatabaseName(AgentRun.ActiveSubjectIndexName);
        builder.HasIndex(r => new { r.FlowId, r.TriggerKey }).IsUnique().HasDatabaseName(AgentRun.TriggerIndexName);
        builder.HasIndex(r => new { r.OrgId, r.Status, r.StartedAt });
        builder.HasIndex(r => r.NextStepAt).HasFilter("\"Status\" = 'Running'").HasDatabaseName("IX_AgentRuns_NextStepAt_Running");
        builder.HasIndex(r => r.BookingId);
        builder.HasIndex(r => r.StartedAt);
        builder.HasIndex(r => r.EndedAt).HasFilter("\"EndedAt\" IS NOT NULL");
        builder.OwnedByFlow();
        builder.HasOne<AgentFlowVersion>().WithMany().HasForeignKey(r => r.FlowVersionId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentStepConfiguration : IEntityTypeConfiguration<AgentStep>
{
    public void Configure(EntityTypeBuilder<AgentStep> builder)
    {
        builder.ToTable("AgentSteps");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.StepKey).HasMaxLength(AgentStep.StepKeyMaxLength).IsRequired();
        builder.Property(s => s.Kind).AsText();
        builder.Property(s => s.AgentName).HasMaxLength(AgentStep.AgentNameMaxLength);
        builder.Property(s => s.Tool).HasMaxLength(AgentStep.ToolMaxLength);
        builder.Property(s => s.IdempotencyKey).HasMaxLength(AgentStep.KeyMaxLength).IsRequired();
        builder.Property(s => s.InputHash).HasMaxLength(AgentStep.HashLength);
        builder.Property(s => s.InputJson).HasColumnName("InputEncrypted");
        builder.Property(s => s.Outcome).AsText();
        builder.Property(s => s.ReasonCode).HasMaxLength(AgentStep.CodeMaxLength);
        builder.Property(s => s.OutputJson).HasColumnName("OutputEncrypted");
        builder.Property(s => s.DetailJson).HasColumnName("DetailEncrypted");
        builder.Property(s => s.EvidenceJson).HasColumnName("EvidenceEncrypted");
        builder.Property(s => s.TraceId).HasMaxLength(AgentStep.TraceIdLength);
        builder.HasIndex(s => new { s.RunId, s.Number }).IsUnique().HasDatabaseName(AgentStep.NumberIndexName);
        builder.HasIndex(s => new { s.OrgId, s.IdempotencyKey }).HasDatabaseName(AgentStep.KeyIndexName);
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(s => s.RunId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentWaitConfiguration : IEntityTypeConfiguration<AgentWait>
{
    public void Configure(EntityTypeBuilder<AgentWait> builder)
    {
        builder.ToTable("AgentWaits");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.StepKey).HasMaxLength(AgentWait.StepKeyMaxLength).IsRequired();
        builder.Property(w => w.Kind).AsText();
        builder.Property(w => w.Code).HasMaxLength(AgentWait.CodeMaxLength).IsRequired();
        builder.Property(w => w.EventType).HasMaxLength(AgentWait.EventMaxLength);
        builder.Property(w => w.QuestionJson).HasColumnName("QuestionEncrypted");
        builder.Property(w => w.Tool).HasMaxLength(AgentWait.ToolMaxLength);
        builder.Property(w => w.InputHash).HasMaxLength(AgentWait.HashLength);
        builder.Property(w => w.Amount).HasPrecision(18, 2);
        builder.Property(w => w.Currency).HasMaxLength(3);
        builder.Property(w => w.ResolutionCode).HasMaxLength(AgentWait.CodeMaxLength);
        builder.Property(w => w.ResolvedByUserId).HasMaxLength(AgentWait.UserIdMaxLength);
        builder.Property(w => w.Option).HasMaxLength(AgentWait.OptionMaxLength);
        builder.Property(w => w.ValueJson).HasColumnName("ValueEncrypted");
        builder.Property(w => w.RowVersion).IsRowVersion();
        builder.HasIndex(w => w.RunId).IsUnique().HasFilter("\"ResolvedAt\" IS NULL").HasDatabaseName(AgentWait.OpenIndexName);
        builder.HasIndex(w => new { w.RunId, w.Tool, w.InputHash }).HasDatabaseName("IX_AgentWaits_RunId_Tool_InputHash");
        builder.HasIndex(w => new { w.OrgId, w.EventType }).HasFilter("\"ResolvedAt\" IS NULL").HasDatabaseName("IX_AgentWaits_OrgId_EventType_Open");
        builder.HasIndex(w => w.WakeAt).HasFilter("\"ResolvedAt\" IS NULL").HasDatabaseName("IX_AgentWaits_WakeAt_Open");
        builder.HasIndex(w => w.Deadline).HasFilter("\"ResolvedAt\" IS NULL").HasDatabaseName("IX_AgentWaits_Deadline_Open");
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(w => w.RunId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentToolExecutionConfiguration : IEntityTypeConfiguration<AgentToolExecution>
{
    public void Configure(EntityTypeBuilder<AgentToolExecution> builder)
    {
        builder.ToTable("AgentToolExecutions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Key).HasMaxLength(AgentToolExecution.KeyMaxLength).IsRequired();
        builder.Property(e => e.UserId).HasMaxLength(AgentToolExecution.UserIdMaxLength).IsRequired();
        builder.Property(e => e.Tool).HasMaxLength(AgentToolExecution.ToolMaxLength).IsRequired();
        builder.Property(e => e.InputHash).HasMaxLength(AgentToolExecution.HashLength).IsRequired();
        builder.Property(e => e.Outcome).AsText();
        builder.Property(e => e.ReasonCode).HasMaxLength(AgentToolExecution.CodeMaxLength);
        builder.Property(e => e.ResultJson).HasColumnName("ResultEncrypted");
        builder.HasIndex(e => new { e.OrgId, e.Key }).IsUnique().HasDatabaseName(AgentToolExecution.KeyIndexName);
        builder.Property(e => e.Violation).HasMaxLength(AgentToolExecution.CodeMaxLength);
        builder.HasIndex(e => e.RunId);
        builder.HasIndex(e => e.StartedAt, "IX_AgentToolExecutions_StartedAt_ToAudit").HasFilter("\"AuditedAt\" IS NULL");
        builder.HasIndex(e => e.StartedAt, "IX_AgentToolExecutions_StartedAt_Violation").HasFilter("\"Violation\" IS NOT NULL");
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(e => e.RunId).OnDelete(DeleteBehavior.Cascade);
        builder.OwnedByOrg();
    }
}

public sealed class AgentTokenUsageConfiguration : IEntityTypeConfiguration<AgentTokenUsage>
{
    public void Configure(EntityTypeBuilder<AgentTokenUsage> builder)
    {
        builder.ToTable("AgentTokenUsages");
        builder.HasKey(u => u.Id);
        builder.Property(u => u.Purpose).HasMaxLength(AgentTokenUsage.PurposeMaxLength).IsRequired();
        builder.HasIndex(u => new { u.OrgId, u.Period, u.Purpose }).IsUnique().HasDatabaseName(AgentTokenUsage.PeriodIndexName);
        builder.OwnedByOrg();
    }
}
