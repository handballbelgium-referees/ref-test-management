using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class SessionPublicationCycleConfiguration : IEntityTypeConfiguration<SessionPublicationCycle>
{
    public void Configure(EntityTypeBuilder<SessionPublicationCycle> builder)
    {
        builder.HasKey(x => new { x.SessionId, x.Cycle });
        builder.HasOne<ExamSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);

        var utc = new ValueConverter<DateTime, DateTime>(
            value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.ClosedAtUtc).HasConversion(utc);
        // The only allowed update is the first reopening. Concurrent attempts must still see NULL.
        builder.Property(x => x.ReopenedAtUtc).HasConversion(utc).IsConcurrencyToken();
    }
}
