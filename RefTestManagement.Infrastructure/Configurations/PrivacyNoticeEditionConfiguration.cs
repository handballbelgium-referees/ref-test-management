using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class PrivacyNoticeEditionConfiguration : IEntityTypeConfiguration<PrivacyNoticeEdition>
{
    public void Configure(EntityTypeBuilder<PrivacyNoticeEdition> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Ignore(e => e.DomainEvents);
        builder.Property(e => e.NoticeVersion).HasMaxLength(32).IsUnicode(false).IsRequired();
        builder.Property(e => e.Digest).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(e => e.Document).IsRequired();
        builder.Property(e => e.EffectiveAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.HasIndex(e => e.NoticeVersion).IsUnique();
        builder.HasIndex(e => e.EffectiveDate).IsUnique();
        builder.HasIndex(e => e.EffectiveAtUtc).IsUnique();
    }
}
