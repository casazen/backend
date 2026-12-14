using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class MarketingSocialLinkSessionConfiguration : IEntityTypeConfiguration<MarketingSocialLinkSession>
{
    public void Configure(EntityTypeBuilder<MarketingSocialLinkSession> entity)
    {
        // The hash is cleared when the state is used: a state works once, and a used one never matches again.
        entity.HasIndex(s => s.StateHash)
            .IsUnique()
            .HasFilter("\"StateHash\" IS NOT NULL");
        entity.Property(s => s.CandidatesJson).HasDefaultValueSql("'[]'::jsonb");
    }
}
