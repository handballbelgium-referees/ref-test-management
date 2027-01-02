using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class RefTestNoticeEvidenceConfiguration : IEntityTypeConfiguration<RefTestNoticeEvidence>
{
    public void Configure(EntityTypeBuilder<RefTestNoticeEvidence> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Ignore(e => e.DomainEvents);
        builder.Property(e => e.Version).IsConcurrencyToken();
        builder.Property(e => e.Language).HasMaxLength(2).IsUnicode(false).IsRequired();
        builder.Property(e => e.ReplayKey).HasMaxLength(40).IsUnicode(false).IsRequired();
        builder.Property(e => e.AcceptedAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.Property(e => e.StartedAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.HasIndex(e => new { e.RefTestId, e.ReplayKey }).IsUnique();
        builder.HasIndex(e => new { e.RefTestId, e.Purpose, e.OfferedRevision });
        builder.HasOne<RefTest>().WithMany().HasForeignKey(e => e.RefTestId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<PrivacyNoticeEdition>().WithMany().HasForeignKey(e => e.EditionId).OnDelete(DeleteBehavior.Restrict);
    }
}
