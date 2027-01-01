using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class RefTestTemplateConfiguration : IEntityTypeConfiguration<RefTestTemplate>
{
    public void Configure(EntityTypeBuilder<RefTestTemplate> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Version).IsConcurrencyToken();
        builder.Ignore(t => t.DomainEvents);
        builder.Property(t => t.Name).IsRequired().HasMaxLength(RefTestTemplate.MaximumNameLength);
        builder.Property(t => t.SearchName).IsRequired().HasMaxLength(RefTestTemplate.MaximumNameLength);
        builder.Property(t => t.NameKey).IsRequired().IsUnicode(false).HasMaxLength(RefTestTemplate.NameKeyLength);
        builder.HasIndex(t => t.NameKey).IsUnique();
        builder.HasIndex(t => new { t.RetiredAtUtc, t.SearchName, t.Id });

        // The aggregate opens the versioned document on demand. A newer format must still be retireable.
        builder.Ignore(t => t.Configuration);
        builder.Property<string>("_document").HasColumnName("ConfigurationJson")
            .IsRequired().HasMaxLength(ReusableExamConfiguration.MaxDocumentLength);

        var utcTicks = new ValueConverter<DateTime, long>(
            value => value.Ticks, ticks => new DateTime(ticks, DateTimeKind.Utc));
        builder.Property(t => t.CreatedAtUtc).HasConversion(utcTicks);
        builder.Property(t => t.UpdatedAtUtc).HasConversion(utcTicks);
        builder.Property(t => t.RetiredAtUtc).HasConversion(utcTicks);
    }
}
