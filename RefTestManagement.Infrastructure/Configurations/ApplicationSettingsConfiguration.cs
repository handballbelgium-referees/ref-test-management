using Handball.Belgium.RefTestManagement.Domain.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ApplicationSettingsConfiguration : IEntityTypeConfiguration<ApplicationSettings>
{
    public void Configure(EntityTypeBuilder<ApplicationSettings> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Ignore(x => x.DomainEvents);
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.LastReportPauseRevision).HasDefaultValue(0L);
        builder.Property(x => x.Payload).HasMaxLength(ApplicationSettings.MaximumPayloadLength).IsRequired();
    }
}
