using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Routines.Configurations;

internal sealed class RoutineConfiguration : IEntityTypeConfiguration<Routine>
{
    public void Configure(EntityTypeBuilder<Routine> entity)
    {
        entity.HasOne<AgentFlow>()
            .WithMany()
            .HasForeignKey(routine => routine.AgentFlowId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
