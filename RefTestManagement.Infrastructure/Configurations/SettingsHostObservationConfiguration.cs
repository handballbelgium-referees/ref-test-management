using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class SettingsHostObservationConfiguration : IEntityTypeConfiguration<SettingsHostObservation>
{
    public void Configure(EntityTypeBuilder<SettingsHostObservation> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Role).HasMaxLength(8).IsRequired();
        builder.Property(x => x.BaselineMarker).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.LastSeenUtc);
        builder.Property(x => x.LastSeenUtc).HasConversion(value => value,
            value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.MatchedSinceUtc).HasConversion(value => value,
            value => value == null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
    }
}
