using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class ResultDeliveryIntentConfiguration : IEntityTypeConfiguration<ResultDeliveryIntent>
{
    public void Configure(EntityTypeBuilder<ResultDeliveryIntent> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Ignore(x => x.DomainEvents);
        builder.Ignore(x => x.IsAutomatic);
        builder.Property(x => x.Version).IsConcurrencyToken();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.Content).HasConversion<string>().HasMaxLength(16);

        var utc = new ValueConverter<DateTime, DateTime>(
            value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.CreatedAtUtc).HasConversion(utc);
        builder.Property(x => x.DueAtUtc).HasConversion(utc);
        builder.Property(x => x.UpdatedAtUtc).HasConversion(utc);
        builder.Property(x => x.DispatchStartedAtUtc).HasConversion(utc);
        builder.Property(x => x.AcceptedAtUtc).HasConversion(utc);

        // Keep delivery evidence after deletion without retaining any contact data.
        builder.HasIndex(x => new { x.RefTestId, x.Status });
        builder.HasIndex(x => new { x.Status, x.DueAtUtc });
        builder.HasIndex(x => new { x.CompletionKey, x.Content, x.RequestId })
            .IsUnique().HasDatabaseName("UX_ResultDeliveryIntents_Completion_Stage_Request");
    }
}
