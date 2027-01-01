using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class MailboxReviewRequirementConfiguration : IEntityTypeConfiguration<MailboxReviewRequirement>
{
    public void Configure(EntityTypeBuilder<MailboxReviewRequirement> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Version).IsConcurrencyToken();
        builder.Ignore(r => r.DomainEvents);
        builder.Property(r => r.EmailLookupKey).HasField("_emailLookupKey")
            .UsePropertyAccessMode(PropertyAccessMode.Field).IsRequired().HasMaxLength(32);
        builder.HasIndex(r => r.EmailLookupKey).IsUnique();
        builder.Property(r => r.RaisedAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.Property(r => r.ReviewDueAtUtc).HasConversion(ParticipantGroupConfiguration.UtcTicks);
        builder.HasIndex(r => new { r.ReviewDueAtUtc, r.Id });
    }
}
