using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class PublicationReceiptConfiguration : IEntityTypeConfiguration<PublicationReceipt>
{
    public void Configure(EntityTypeBuilder<PublicationReceipt> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Ignore(x => x.DomainEvents);
        builder.HasIndex(x => x.RequestId).IsUnique();
        builder.Property(x => x.ActorHash).HasMaxLength(64).IsRequired();
        builder.Property(x => x.IntentHash).HasMaxLength(64).IsRequired();
        builder.Property(x => x.CommittedAtUtc).HasConversion(
            value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
