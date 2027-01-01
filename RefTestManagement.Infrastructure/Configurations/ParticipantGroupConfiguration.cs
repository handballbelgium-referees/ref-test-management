using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ParticipantGroupConfiguration : IEntityTypeConfiguration<ParticipantGroup>
{
    // Use ticks so the exact expiry boundary and reviewed instants survive every provider.
    internal static readonly ValueConverter<DateTime, long> UtcTicks =
        new(value => value.Ticks, ticks => new DateTime(ticks, DateTimeKind.Utc));

    public void Configure(EntityTypeBuilder<ParticipantGroup> builder)
    {
        builder.HasKey(g => g.Id);
        builder.Property(g => g.Id).ValueGeneratedNever();
        builder.Property(g => g.Version).IsConcurrencyToken();
        builder.Ignore(g => g.DomainEvents);
        builder.Property(g => g.Name).IsRequired().HasMaxLength(100);
        builder.Property(g => g.SearchName).IsRequired().HasMaxLength(100);
        builder.Property(g => g.NameKey).IsRequired().IsUnicode(false).HasMaxLength(66);
        builder.HasIndex(g => g.NameKey).IsUnique();
        builder.HasIndex(g => new { g.RetiredAtUtc, g.SearchName, g.Id });
        builder.Property(g => g.CreatedAtUtc).HasConversion(UtcTicks);
        builder.Property(g => g.UpdatedAtUtc).HasConversion(UtcTicks);
        builder.Property(g => g.RetiredAtUtc).HasConversion(UtcTicks);
        builder.HasMany(g => g.Members).WithOne().HasForeignKey(m => m.GroupId).IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(g => g.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
