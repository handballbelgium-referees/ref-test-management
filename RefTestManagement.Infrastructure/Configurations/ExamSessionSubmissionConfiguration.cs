using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ExamSessionSubmissionConfiguration : IEntityTypeConfiguration<ExamSessionSubmission>
{
    public void Configure(EntityTypeBuilder<ExamSessionSubmission> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Ignore(x => x.DomainEvents);
        builder.HasOne<ExamSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasAlternateKey(x => new { x.SessionId, x.RequestId });
        builder.Property(x => x.Operation).HasConversion<string>().HasMaxLength(16);
        // Receipts are append-only and the read-only collection cannot be mutated in place.
        builder.Property(x => x.Outcomes).IsRequired().HasConversion(
            outcomes => JsonSerializer.Serialize(outcomes, JsonSerializerOptions.Default),
            json => JsonSerializer.Deserialize<ExamSessionOutcome[]>(json, JsonSerializerOptions.Default)!.AsReadOnly(),
            new ValueComparer<IReadOnlyList<ExamSessionOutcome>>(
                (left, right) => left!.SequenceEqual(right!),
                values => values.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                values => values));
    }
}
