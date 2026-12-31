using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public sealed class MailDispatchReceiptConfiguration : IEntityTypeConfiguration<MailDispatchReceipt>
{
    public void Configure(EntityTypeBuilder<MailDispatchReceipt> builder)
    {
        builder.HasKey(r => new { r.JobId, r.Slot });
        builder.Property(r => r.Slot).IsUnicode(false).HasMaxLength(64);
        builder.Property(r => r.State).HasConversion<string>().HasMaxLength(16);
        builder.Property(r => r.Version).IsConcurrencyToken();
        builder.HasOne<Job>().WithMany().HasForeignKey(r => r.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}
