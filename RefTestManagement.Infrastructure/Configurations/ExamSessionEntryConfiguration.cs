using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ExamSessionEntryConfiguration : IEntityTypeConfiguration<ExamSessionEntry>
{
    public void Configure(EntityTypeBuilder<ExamSessionEntry> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Ignore(x => x.DomainEvents);
        builder.Property(x => x.Version).IsConcurrencyToken();
        builder.Property(x => x.Disposition).HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.Failure).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.ProtectedMatch).HasMaxLength(2048);
        builder.Property(x => x.EmailLookupKey).HasMaxLength(32);

        builder.HasOne<ExamSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ExamSessionSubmission>().WithMany()
            .HasForeignKey(x => new { x.SessionId, x.SubmissionId })
            .HasPrincipalKey(x => new { x.SessionId, x.RequestId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.SessionId, x.RowKey }).IsUnique();
        builder.HasIndex(x => new { x.SessionId, x.SubmissionId, x.Position }).IsUnique();
        builder.HasIndex(x => new { x.SessionId, x.SubmittedAtUtc, x.Position, x.Id });
        builder.HasIndex(x => x.RetryExpiresAtUtc);
        builder.HasIndex(x => x.EmailLookupKey);
    }
}
