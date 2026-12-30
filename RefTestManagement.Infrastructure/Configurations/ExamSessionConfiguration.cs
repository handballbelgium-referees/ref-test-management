using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ExamSessionConfiguration : IEntityTypeConfiguration<ExamSession>
{
    public void Configure(EntityTypeBuilder<ExamSession> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Ignore(x => x.DomainEvents);
        builder.Property(x => x.Version).IsConcurrencyToken();
        builder.Property(x => x.Name).HasMaxLength(256).IsRequired();
        builder.HasOne<RefTestTitle>().WithMany().HasForeignKey(x => x.TitleId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.CreationRequestId).IsUnique();
        builder.HasIndex(x => new { x.CreatedAtUtc, x.Id });

        // Store the immutable selection and its ordered IDs together. No owned child entity
        // should be audited independently of the session or truncate a full 200-question draw.
        builder.Property(x => x.Settings).IsRequired().HasConversion(
            settings => JsonSerializer.Serialize(settings, JsonSerializerOptions.Default),
            json => JsonSerializer.Deserialize<ExamSessionSettings>(json, JsonSerializerOptions.Default)!);
    }
}
