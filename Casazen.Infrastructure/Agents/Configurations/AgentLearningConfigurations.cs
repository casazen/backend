using Casazen.Core.Agents.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Agents.Configurations;

public sealed class AgentMemoryConfiguration : IEntityTypeConfiguration<AgentMemory>
{
    public void Configure(EntityTypeBuilder<AgentMemory> builder)
    {
        builder.ToTable("AgentMemories");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Scope).AsText();
        builder.Property(m => m.SubjectType).HasMaxLength(AgentMemory.SubjectTypeMaxLength);
        builder.Property(m => m.Key).HasMaxLength(AgentMemory.KeyMaxLength).IsRequired();
        builder.Property(m => m.Value).HasColumnName("ValueEncrypted").IsRequired();
        builder.Property(m => m.Source).AsText();
        builder.Property(m => m.SourceReference).HasMaxLength(AgentMemory.ReferenceMaxLength);
        builder.Property(m => m.Trust).AsText();
        builder.Property(m => m.Status).AsText();
        builder.Property(m => m.CreatedByUserId).HasMaxLength(AgentMemory.UserIdMaxLength);
        builder.Property(m => m.DecidedByUserId).HasMaxLength(AgentMemory.UserIdMaxLength);

        // A memory of the organization has no subject: without this two of them with the same key would both be active.
        builder.HasIndex(m => new { m.OrgId, m.Scope, m.SubjectId, m.Key }).IsUnique().AreNullsDistinct(false)
            .HasFilter("\"Status\" = 'Active'").HasDatabaseName(AgentMemory.ActiveKeyIndexName);
        builder.HasIndex(m => new { m.OrgId, m.Status, m.Scope });
        builder.HasIndex(m => new { m.SubjectType, m.SubjectId });
        builder.OwnedByOrg();
    }
}

public sealed class AgentLessonConfiguration : IEntityTypeConfiguration<AgentLesson>
{
    public void Configure(EntityTypeBuilder<AgentLesson> builder)
    {
        builder.ToTable("AgentLessons");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Kind).AsText();
        builder.Property(l => l.Tool).HasMaxLength(AgentLesson.ToolMaxLength);
        builder.Property(l => l.Condition).HasMaxLength(AgentLesson.ConditionMaxLength);
        builder.Property(l => l.Cause).HasColumnName("CauseEncrypted").IsRequired();
        builder.Property(l => l.Fix).HasColumnName("FixEncrypted").IsRequired();
        builder.Property(l => l.Signature).HasMaxLength(AgentLesson.SignatureLength).IsRequired();
        builder.Property(l => l.Status).AsText();
        builder.HasIndex(l => new { l.OrgId, l.FlowId, l.Signature }).HasDatabaseName(AgentLesson.SignatureIndexName);
        builder.OwnedByFlow();
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(l => l.RunId).OnDelete(DeleteBehavior.SetNull);
        builder.OwnedByOrg();
    }
}

public sealed class AgentCandidateConfiguration : IEntityTypeConfiguration<AgentCandidate>
{
    public void Configure(EntityTypeBuilder<AgentCandidate> builder)
    {
        builder.ToTable("AgentCandidates");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Signature).HasMaxLength(AgentCandidate.SignatureLength);
        builder.Property(c => c.DefinitionJson).HasColumnName("DefinitionEncrypted").IsRequired();
        builder.Property(c => c.Summary).HasColumnName("SummaryEncrypted").IsRequired();
        builder.Property(c => c.ResultsJson).HasColumnName("ResultsEncrypted").IsRequired();
        builder.Property(c => c.Status).AsText();
        builder.Property(c => c.DecidedByUserId).HasMaxLength(AgentCandidate.UserIdMaxLength);
        builder.HasIndex(c => new { c.OrgId, c.FlowId, c.Status }).HasDatabaseName(AgentCandidate.FlowIndexName);
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}

public sealed class AgentTestCaseConfiguration : IEntityTypeConfiguration<AgentTestCase>
{
    public void Configure(EntityTypeBuilder<AgentTestCase> builder)
    {
        builder.ToTable("AgentTestCases");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Label).HasMaxLength(AgentTestCase.LabelMaxLength).IsRequired();
        builder.Property(c => c.FactsJson).HasColumnName("FactsEncrypted").IsRequired();
        builder.Property(c => c.ExpectedOutcome).HasMaxLength(AgentTestCase.ExpectedMaxLength).IsRequired();
        builder.Property(c => c.Origin).AsText();
        builder.Property(c => c.SourceSubjectType).HasMaxLength(AgentTestCase.SubjectTypeMaxLength);
        builder.HasIndex(c => new { c.OrgId, c.FlowId });
        builder.HasIndex(c => c.SourceBookingId);
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}

public sealed class OperatorActionConfiguration : IEntityTypeConfiguration<OperatorAction>
{
    public void Configure(EntityTypeBuilder<OperatorAction> builder)
    {
        builder.ToTable("OperatorActions");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.UserId).HasMaxLength(OperatorAction.UserIdMaxLength).IsRequired();
        builder.Property(a => a.ActionCode).HasMaxLength(OperatorAction.CodeMaxLength).IsRequired();
        builder.Property(a => a.SubjectType).HasMaxLength(OperatorAction.SubjectTypeMaxLength).IsRequired();
        builder.Property(a => a.Moment).HasMaxLength(OperatorAction.MomentMaxLength);
        builder.Property(a => a.Conditions).HasMaxLength(OperatorAction.ConditionsMaxLength);
        builder.HasIndex(a => new { a.OrgId, a.UserId, a.OccurredAt }).HasDatabaseName(OperatorAction.RecentIndexName);
        builder.HasIndex(a => a.OccurredAt);
        builder.OwnedByOrg();
    }
}

public sealed class AutomationSuggestionConfiguration : IEntityTypeConfiguration<AutomationSuggestion>
{
    public void Configure(EntityTypeBuilder<AutomationSuggestion> builder)
    {
        builder.ToTable("AutomationSuggestions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.UserId).HasMaxLength(AutomationSuggestion.UserIdMaxLength).IsRequired();
        builder.Property(s => s.Signature).HasMaxLength(AutomationSuggestion.SignatureLength).IsRequired();
        builder.Property(s => s.ActionCode).HasMaxLength(AutomationSuggestion.CodeMaxLength).IsRequired();
        builder.Property(s => s.Consistency).HasPrecision(5, 4);
        builder.Property(s => s.DetailJson).HasColumnName("DetailEncrypted").IsRequired();
        builder.Property(s => s.Status).AsText();
        builder.HasIndex(s => new { s.OrgId, s.UserId, s.Signature }).IsUnique().HasDatabaseName(AutomationSuggestion.SignatureIndexName);
        builder.HasOne<AgentFlow>().WithMany().HasForeignKey(s => s.FlowId).OnDelete(DeleteBehavior.SetNull);
        builder.OwnedByOrg();
    }
}

public sealed class AgentBuilderSignalConfiguration : IEntityTypeConfiguration<AgentBuilderSignal>
{
    public void Configure(EntityTypeBuilder<AgentBuilderSignal> builder)
    {
        builder.ToTable("AgentBuilderSignals");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.Kind).HasConversion<string>().HasMaxLength(AgentBuilderSignal.TopicMaxLength).IsRequired();
        builder.Property(e => e.UserId).HasMaxLength(AgentBuilderExperience.UserIdMaxLength);
        builder.Property(e => e.Functions).HasMaxLength(AgentBuilderExperience.CodesMaxLength).IsRequired();
        builder.Property(e => e.Solution).HasMaxLength(AgentBuilderSignal.SolutionMaxLength).IsRequired();
        builder.Property(e => e.Topic).HasMaxLength(AgentBuilderSignal.TopicMaxLength).IsRequired();
        builder.Property(e => e.Question).HasColumnName("QuestionEncrypted");
        builder.Property(e => e.Answer).HasColumnName("AnswerEncrypted");
        builder.HasIndex(e => new { e.OrgId, e.Kind, e.Solution }).HasDatabaseName(AgentBuilderSignal.SolutionIndexName);
        builder.HasIndex(e => e.CreatedAt);
        builder.OwnedByOrg();
    }
}

public sealed class AgentBuilderExperienceConfiguration : IEntityTypeConfiguration<AgentBuilderExperience>
{
    public void Configure(EntityTypeBuilder<AgentBuilderExperience> builder)
    {
        builder.ToTable("AgentBuilderExperiences");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.UserId).HasMaxLength(AgentBuilderExperience.UserIdMaxLength);
        builder.Property(e => e.Asked).HasColumnName("AskedEncrypted").IsRequired();
        builder.Property(e => e.PlanJson).HasColumnName("PlanEncrypted");
        builder.Property(e => e.Functions).HasMaxLength(AgentBuilderExperience.CodesMaxLength).IsRequired();
        builder.Property(e => e.Corrections).HasMaxLength(AgentBuilderExperience.CodesMaxLength).IsRequired();
        builder.Property(e => e.Refused).HasMaxLength(AgentBuilderExperience.CodesMaxLength).IsRequired();

        // One for each flow: accepting a change of it takes the place of what was accepted before.
        builder.HasIndex(e => new { e.OrgId, e.FlowId }).IsUnique().HasDatabaseName(AgentBuilderExperience.FlowIndexName);
        builder.HasIndex(e => e.CreatedAt);
        builder.OwnedByFlow();
        builder.OwnedByOrg();
    }
}
