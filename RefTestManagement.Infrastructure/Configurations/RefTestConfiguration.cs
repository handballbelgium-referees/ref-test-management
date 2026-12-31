using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Configurations;

public class RefTestConfiguration : IEntityTypeConfiguration<RefTest>
{
    public void Configure(EntityTypeBuilder<RefTest> builder)
    {
        builder.HasKey(x => x.Id);

        builder.HasOne<ExamSessionEntry>()
            .WithMany()
            .HasForeignKey(x => x.ExamSessionEntryId)
            .OnDelete(DeleteBehavior.Restrict);
        // SQL Server's nullable unique index convention adds IS NOT NULL for standalone tests.
        builder.HasIndex(x => x.ExamSessionEntryId).IsUnique();

        // Optimistic concurrency. EF adds Version to the WHERE clause of every UPDATE and DELETE,
        // so a save built from a stale read affects zero rows and raises
        // DbUpdateConcurrencyException instead of overwriting a concurrent edit.
        builder.Property(x => x.Version)
            .IsConcurrencyToken();
        
        builder.HasOne(x => x.Title)
            .WithMany()
            .HasForeignKey(x => x.TitleId)
            .IsRequired();

        builder.Property(x => x.FirstName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.LastName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.Email)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.EmailLookupKey)
            .HasMaxLength(32);

        builder.Property(x => x.SendInvitationsAutomatically);
        builder.Property(x => x.InvitationSentAt);

        builder.Property(x => x.Token)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.ProtectedInvitationToken)
            .IsRequired(false)
            .HasMaxLength(2048);

        builder.HasIndex(x => x.Token)
            .IsUnique();

        builder.Property(x => x.NumberOfQuestions)
            .IsRequired();

        builder.Property(x => x.MaxTimeInMinutes)
            .IsRequired();

        ConfigureIdList(builder.Property(x => x.QuestionIds));

        builder.Property(x => x.Status)
            .IsRequired()
            .HasConversion<string>();

        builder.Property(x => x.CreatedAt)
            .IsRequired();

        builder.Property(x => x.ExpiredAt);

        builder.Property(x => x.Percentage);
        builder.Property(x => x.ScoringPolicy).HasConversion(
            value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
            json => ReadPolicy(json));
        builder.Property(x => x.PublicationPolicy).HasConversion(
            value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
            json => ReadPublicationPolicy(json));
        builder.Property(x => x.PublicationNeedsReview).HasDefaultValue(false);

        // Preserve the full instant across providers, including sub-microsecond precision.
        // An adoption stamp must still exactly match the policy's JSON freeze time on reload.
        var utcTicks = new ValueConverter<DateTime, long>(
            value => value.Ticks, ticks => new DateTime(ticks, DateTimeKind.Utc));
        builder.Property(x => x.ScorePublishedAtUtc).HasColumnName("score_published_at_utc").HasConversion(utcTicks);
        builder.Property(x => x.ReviewPublishedAtUtc).HasColumnName("review_published_at_utc").HasConversion(utcTicks);
        // Lowercase identifiers need no provider-specific quoting in this shared constraint.
        builder.ToTable(table => table.HasCheckConstraint("CK_RefTests_ReviewRequiresScore",
            "review_published_at_utc IS NULL OR (score_published_at_utc IS NOT NULL AND review_published_at_utc >= score_published_at_utc)"));
        
        ConfigureIdList(builder.Property(x => x.SelectedAnswerIds));

        builder.Property(x => x.QuestionScore);
        builder.Property(x => x.StartedAt);
        ConfigureIdList(builder.Property(x => x.WrongQuestionIds));
        
        ConfigureIdList(builder.Property(x => x.WrongAnswerIds));

        builder.Property(x => x.SendResultsAutomatically);
        builder.Property(x => x.ResultsSentAt);

        builder.Property(x => x.PrivacyNoticeVersion)
            .HasMaxLength(32);

        builder.Property(x => x.PrivacyNoticeAcceptedAt);

        builder.Property(x => x.RejectionReason)
            .HasMaxLength(1000);

        builder.Property(x => x.IsAnonymized)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.AnonymizedAt);

        builder.HasIndex(x => x.IsAnonymized);

        // SQLite, SQL Server and MySQL can materialize UTC instants with Unspecified kind.
        // Restore the kind without shifting the stored wall time.
        var utc = new ValueConverter<DateTime, DateTime>(
            value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.ScheduledAt).HasConversion(utc);
        builder.Property(x => x.StartBeforeUtc).HasConversion(utc);
        builder.Property(x => x.InvitationAtUtc).HasConversion(utc);
        builder.Property(x => x.ScheduledInvitationMode).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.ScheduleTimeZoneId).HasMaxLength(RefTestSchedule.MaxTimeZoneIdLength);

        builder.Property(x => x.CreatorName)
            .HasMaxLength(256)
            .HasDefaultValue(string.Empty);

        builder.Property(x => x.CreatorEmail)
            .HasMaxLength(256)
            .HasDefaultValue(string.Empty);

        builder.HasIndex(x => x.Email);
        builder.HasIndex(x => x.EmailLookupKey)
            .HasDatabaseName("IX_RefTests_EmailLookupKey");
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.CreatedAt);

        // Both background sweeps filter on a combination, not on any one of these columns, and a
        // single-column index cannot serve a combination. Without these the expiration sweep scans
        // the table every five minutes and the retention sweep scans it every day.
        //
        // Column order follows selectivity: Status narrows hardest, and IsAnonymized then removes
        // the rows erasure has already dealt with.
        builder
            .HasIndex(x => new { x.Status, x.IsAnonymized, x.StartedAt })
            .HasDatabaseName("IX_RefTests_Status_IsAnonymized_StartedAt");

        builder
            .HasIndex(x => new { x.Status, x.IsAnonymized, x.CreatedAt })
            .HasDatabaseName("IX_RefTests_Status_IsAnonymized_CreatedAt");

        builder
            .HasIndex(x => new { x.Status, x.IsAnonymized, x.StartBeforeUtc })
            .HasDatabaseName("IX_RefTests_Status_IsAnonymized_StartBeforeUtc");

        // Retention keys off whichever timestamp marks the end of the test's life, and which one
        // that is depends on the status.
        builder
            .HasIndex(x => new { x.Status, x.IsAnonymized, x.CompletedAt })
            .HasDatabaseName("IX_RefTests_Status_IsAnonymized_CompletedAt");

        builder
            .HasIndex(x => new { x.Status, x.IsAnonymized, x.ExpiredAt })
            .HasDatabaseName("IX_RefTests_Status_IsAnonymized_ExpiredAt");
    }

    /// <summary>
    /// Stores an ID list as a comma-separated string. The comparer compares by content and
    /// snapshots a copy, so change tracking sees a replaced list as modified.
    /// </summary>
    private static void ConfigureIdList(PropertyBuilder<IReadOnlyList<string>> property)
        => property
            .HasConversion(
                v => string.Join(',', v),
                v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList())
            .HasMaxLength(4000)
            .Metadata.SetValueComparer(new ValueComparer<IReadOnlyList<string>>(
                (c1, c2) => c1!.SequenceEqual(c2!),
                c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                c => c.ToList()));

    private static ScoringPolicy ReadPolicy(string json) =>
        JsonSerializer.Deserialize<ScoringPolicy>(json, JsonSerializerOptions.Default)
        ?? throw new JsonException("Invalid stored scoring policy.");

    private static PublicationPolicy ReadPublicationPolicy(string json) =>
        JsonSerializer.Deserialize<PublicationPolicy>(json, JsonSerializerOptions.Default)
        ?? throw new JsonException("Invalid stored publication policy.");
}
