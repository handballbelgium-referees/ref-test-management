using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ParticipantGroupMemberConfiguration : IEntityTypeConfiguration<ParticipantGroupMember>
{
    public void Configure(EntityTypeBuilder<ParticipantGroupMember> builder)
    {
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.Version).IsConcurrencyToken();
        builder.Ignore(m => m.DomainEvents);
        builder.Ignore(m => m.Contact);
        builder.Property(m => m.FirstName).IsRequired().HasMaxLength(256);
        builder.Property(m => m.LastName).IsRequired().HasMaxLength(256);
        builder.Property(m => m.Email).IsRequired().HasMaxLength(256);
        builder.Property(m => m.EmailLookupKey).HasField("_emailLookupKey")
            .UsePropertyAccessMode(PropertyAccessMode.Field).IsRequired().HasMaxLength(32);
        builder.Property(m => m.ConfirmedAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.Property(m => m.ExpiresAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.HasIndex(m => new { m.GroupId, m.Id });
        builder.HasIndex(m => new { m.ExpiresAtUtc, m.Id });
        builder.HasIndex(m => m.EmailLookupKey);
    }
}
