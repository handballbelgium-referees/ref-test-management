using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Configurations;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure;

public class RefTestManagementContext(DbContextOptions<RefTestManagementContext> options)
    : DbContext(options), IJobPersistenceContext, IDataProtectionKeyContext
{
    public DbSet<RefTest> RefTests { get; set; } = null!;
    public DbSet<PrivacyNoticeEdition> PrivacyNoticeEditions { get; set; } = null!;
    public DbSet<RefTestNoticeEvidence> RefTestNoticeEvidence { get; set; } = null!;
    public DbSet<RefTestTemplate> RefTestTemplates { get; set; } = null!;
    public DbSet<ParticipantGroup> ParticipantGroups { get; set; } = null!;
    public DbSet<ParticipantGroupMember> ParticipantGroupMembers { get; set; } = null!;
    public DbSet<RefTestTitle> RefTestTitles { get; set; } = null!;
    public DbSet<ExamSession> ExamSessions { get; set; } = null!;
    public DbSet<ExamSessionEntry> ExamSessionEntries { get; set; } = null!;
    public DbSet<ExamSessionSubmission> ExamSessionSubmissions { get; set; } = null!;
    public DbSet<SessionPublicationCycle> SessionPublicationCycles { get; set; } = null!;
    public DbSet<PublicationReceipt> PublicationReceipts { get; set; } = null!;
    public DbSet<ResultDeliveryIntent> ResultDeliveryIntents { get; set; } = null!;
    public DbSet<ApplicationSettings> ApplicationSettings { get; set; } = null!;
    public DbSet<SettingsHostObservation> SettingsHostObservations { get; set; } = null!;
    public DbSet<Job> Jobs { get; set; } = null!;
    public DbSet<MailDispatchReceipt> MailDispatchReceipts { get; set; } = null!;
    public DbSet<MailboxReviewRequirement> MailboxReviewRequirements { get; set; } = null!;
    public DbSet<PersonalDataExportRequest> PersonalDataExportRequests { get; set; } = null!;
    public DbSet<PrivacyWithdrawalChallenge> PrivacyWithdrawalChallenges { get; set; } = null!;
    public DbSet<PrivacyWithdrawalBatch> PrivacyWithdrawalBatches { get; set; } = null!;
    public DbSet<PrivacyWithdrawalBatchTarget> PrivacyWithdrawalBatchTargets { get; set; } = null!;
    public DbSet<AuditEvent> AuditEvents { get; set; } = null!;
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new RefTestTitleConfiguration());
        modelBuilder.ApplyConfiguration(new RefTestTemplateConfiguration());
        modelBuilder.ApplyConfiguration(new ParticipantGroupConfiguration());
        modelBuilder.ApplyConfiguration(new ParticipantGroupMemberConfiguration());
        modelBuilder.ApplyConfiguration(new RefTestConfiguration());
        modelBuilder.ApplyConfiguration(new PrivacyNoticeEditionConfiguration());
        modelBuilder.ApplyConfiguration(new RefTestNoticeEvidenceConfiguration());
        modelBuilder.ApplyConfiguration(new ExamSessionConfiguration());
        modelBuilder.ApplyConfiguration(new ExamSessionEntryConfiguration());
        modelBuilder.ApplyConfiguration(new ExamSessionSubmissionConfiguration());
        modelBuilder.ApplyConfiguration(new SessionPublicationCycleConfiguration());
        modelBuilder.ApplyConfiguration(new PublicationReceiptConfiguration());
        modelBuilder.ApplyConfiguration(new ResultDeliveryIntentConfiguration());
        modelBuilder.ApplyConfiguration(new ApplicationSettingsConfiguration());
        modelBuilder.ApplyConfiguration(new SettingsHostObservationConfiguration());
        modelBuilder.ApplyConfiguration(new JobConfiguration());
        modelBuilder.ApplyConfiguration(new MailDispatchReceiptConfiguration());
        modelBuilder.ApplyConfiguration(new MailboxReviewRequirementConfiguration());
        modelBuilder.ApplyConfiguration(new PersonalDataExportRequestConfiguration());
        modelBuilder.ApplyConfiguration(new PrivacyWithdrawalChallengeConfiguration());
        modelBuilder.ApplyConfiguration(new PrivacyWithdrawalBatchConfiguration());
        modelBuilder.ApplyConfiguration(new PrivacyWithdrawalBatchTargetConfiguration());
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AuditEvent).Assembly);

        // MySQL maps VARCHAR(n) in utf8mb4 to n×4 bytes toward the 65535-byte row size limit.
        // These unindexed documents and ID lists can exceed that limit.
        if (Database.ProviderName == "MySql.EntityFrameworkCore")
        {
            modelBuilder.Entity<PrivacyNoticeEdition>().Property(e => e.Document).HasColumnType("longtext");
            // The MySQL reader returns DATE as DateTime. Keep a calendar date with no time-zone conversion.
            modelBuilder.Entity<PrivacyNoticeEdition>().Property(e => e.EffectiveDate)
                .HasConversion(date => date.ToDateTime(TimeOnly.MinValue), value => DateOnly.FromDateTime(value))
                .HasColumnType("date");
            modelBuilder.Entity<RefTestTemplate>().Property<string>("_document").HasColumnType("longtext");
            modelBuilder.Entity<ExamSession>().Property(x => x.Settings).HasColumnType("longtext");
            modelBuilder.Entity<ExamSessionSubmission>().Property(x => x.Outcomes).HasColumnType("longtext");
            modelBuilder.Entity<RefTest>(b =>
            {
                b.Property(x => x.QuestionIds).HasColumnType("longtext");
                b.Property(x => x.SelectedAnswerIds).HasColumnType("longtext");
                b.Property(x => x.WrongQuestionIds).HasColumnType("longtext");
                b.Property(x => x.WrongAnswerIds).HasColumnType("longtext");
            });
        }

        base.OnModelCreating(modelBuilder);
    }

    public Task<int> SaveChangesWithRetryAsync(CancellationToken cancellationToken = default)
    {
        var strategy = Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(cancellationToken, SaveChangesAsync);
    }
}
