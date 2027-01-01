using System.Data.Common;
using System.Reflection;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewChallengeTests
{
    private const string Address = "fixture@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly DateTime _now = DateTime.UtcNow;

    private static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database,
        params IInterceptor[] interceptors) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]);

    private JobEnqueueService Queue(RefTestManagementContext db) =>
        new(db, new RefTestInvitationTokenProtection(_keys), NullLogger<JobEnqueueService>.Instance);

    private PersonalDataExportRequestService Export(RefTestManagementContext db) =>
        new(db, Queue(db), new PersonalDataExportKeyProtection(_keys), new(),
            NullLogger<PersonalDataExportRequestService>.Instance);

    private PrivacyWithdrawalRequestService Withdrawal(RefTestManagementContext db, TimeProvider? clock = null) =>
        new(db, Queue(db), new PersonalDataExportKeyProtection(_keys),
            new RefTestSessionTokenService(_keys, clock ?? TimeProvider.System), new(), new(),
            NullLogger<PrivacyWithdrawalRequestService>.Instance, clock);

    private async Task<RefTest> SeedAsync(TemplateDatabase database)
    {
        var title = RefTestTitle.Create("Fixture");
        var exam = RefTest.Create(title.Id, "Synthetic", "Entry", Address, 1, 15, ["q"], false, false, now: _now);
        database.Db.AddRange(title, exam);
        await database.Db.SaveChangesAsync(Ct);
        database.Db.ChangeTracker.Clear();
        return exam;
    }

    // Introduce retained evidence directly, simulating a legacy source that did not invalidate a live link.
    private async Task<ParticipantGroup> AddLegacyConflictAsync(TemplateDatabase database)
    {
        var group = ParticipantGroup.Create("Legacy", _now);
        group.Add(1, ParticipantContact.Create("Other", "Entry", Address.ToUpperInvariant()), true, false, _now);
        await using var db = await database.Factory().CreateDbContextAsync(Ct);
        db.ParticipantGroups.Add(group);
        await db.SaveChangesAsync(Ct);
        return group;
    }

    private async Task IssueAsync(TemplateDatabase database, bool withdrawal)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        if (withdrawal) await Withdrawal(db).RequestAsync(Address, Ct);
        else await Export(db).RequestAsync(Address, Ct);
    }

    private async Task<string> KeyAsync(TemplateDatabase database, bool withdrawal)
    {
        var copy = withdrawal
            ? await database.Db.PrivacyWithdrawalChallenges.Select(c => c.ProtectedDeliveryKey).SingleAsync(Ct)
            : await database.Db.PersonalDataExportRequests.Select(r => r.ProtectedDeliveryKey).SingleAsync(Ct);
        return new PersonalDataExportKeyProtection(_keys).Unprotect(Assert.IsType<string>(copy));
    }

    private async Task<bool> ConfirmAsync(TemplateDatabase database, bool withdrawal, string key,
        params IInterceptor[] interceptors)
    {
        await using var db = await Audited(database, interceptors).CreateDbContextAsync(Ct);
        return withdrawal
            ? await Withdrawal(db).ConfirmAsync(key, Ct)
            : await Export(db).ConfirmAsync(key, Ct);
    }

    private async Task<int> DispatchAsync(TemplateDatabase database, bool withdrawal, Func<Task>? afterRender = null,
        params IInterceptor[] interceptors)
    {
        await using var worker = await Audited(database, interceptors).CreateDbContextAsync(Ct);
        var job = await worker.Jobs.SingleAsync(Ct);
        if (job.Status == JobStatus.Pending)
        {
            job.MarkAsProcessing(TimeSpan.FromMinutes(2), _now);
            await worker.SaveChangesAsync(Ct);
        }
        var handedOff = 0;
        var email = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)email).Call = (_, args) =>
            RenderAsync((Func<CancellationToken, Task<bool>>)args[3]!);
        async Task<bool> RenderAsync(Func<CancellationToken, Task<bool>> canSend)
        {
            if (afterRender is not null) await afterRender();
            if (!await canSend(Ct)) return false;
            handedOff++;
            return true;
        }
        var protection = new PersonalDataExportKeyProtection(_keys);
        IJobHandler handler = withdrawal
            ? new PrivacyWithdrawalChallengeEmailJobHandler(worker, email, protection, new(),
                NullLogger<PrivacyWithdrawalChallengeEmailJobHandler>.Instance)
            : new PersonalDataExportChallengeEmailJobHandler(worker, email, protection,
                NullLogger<PersonalDataExportChallengeEmailJobHandler>.Instance);
        await handler.HandleAsync(job, Ct);
        if (handedOff != 0)
        {
            await worker.Entry(job).ReloadAsync(Ct);
            job.MarkAsCompleted();
            await worker.SaveChangesAsync(Ct);
        }
        return handedOff;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryAtRequestSurvivesAGroupRemovalAndLeavesTheIndividualCredentialUsable(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var exam = await SeedAsync(database);
        var token = exam.GetIssuedToken();
        var legacy = await AddLegacyConflictAsync(database);
        await IssueAsync(database, withdrawal);
        var marker = await db.MailboxReviewRequirements.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(MailboxReviewReason.ConflictingRecords, marker.Reason);
        await new GroupStoreFixture(database) { Now = _now.AddMinutes(1) }.Store().ChangeAsync(
            new(new(legacy.Id, legacy.Version), ParticipantGroupChange.Retired), Ct);
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(Ct));
        await IssueAsync(database, !withdrawal);
        await IssueAsync(database, withdrawal);
        Assert.False(await db.PrivacyWithdrawalChallenges.AnyAsync(Ct));
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
        Assert.Equal(marker.Id, await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct));

        await using var participant = await Audited(database).CreateDbContextAsync(Ct);
        Assert.True(await Withdrawal(participant).RequestForParticipantAsync(token, Ct));
        var target = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, target.Authority);
        Assert.Equal(exam.Id, target.RefTestId);
        Assert.Null(target.HeldAtUtc);
        Assert.Equal(JobType.PrivacyWithdrawalBatch, (await db.Jobs.SingleAsync(Ct)).JobType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictBetweenRenderingAndHandoffCancelsDeliveryWithoutVerifyingAnyone(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        await SeedAsync(database);
        await IssueAsync(database, withdrawal);
        var key = await KeyAsync(database, withdrawal);
        Assert.Equal(0, await DispatchAsync(database, withdrawal, () => AddLegacyConflictAsync(database)));
        var job = await db.Jobs.SingleAsync(Ct);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Empty(job.Payload);
        Assert.False(await ConfirmAsync(database, withdrawal, key));
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await db.PrivacyWithdrawalChallenges.AnyAsync(c =>
            c.VerifiedAt != null || c.KeyHash != null || c.ProtectedDeliveryKey != null, Ct));
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(r =>
            r.VerifiedAt != null || r.KeyHash != null || r.ProtectedDeliveryKey != null || r.HeldAtUtc != null, Ct));
        Assert.False(await db.PrivacyWithdrawalBatches.AnyAsync(Ct));
        Assert.True(await db.ParticipantGroupMembers.AnyAsync(Ct));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AValidKeyAtDiscoveryCreatesExactlyOnePrivateObligationAndNoAutomaticWork(
        bool withdrawal, bool lostAcknowledgement)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        await SeedAsync(database);
        await IssueAsync(database, withdrawal);
        var key = await KeyAsync(database, withdrawal);
        Assert.Equal(1, await DispatchAsync(database, withdrawal));
        await AddLegacyConflictAsync(database);
        Assert.False(await ConfirmAsync(database, withdrawal, TokenService.GenerateBase64Url(32)));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        var fault = new LostAcknowledgement();
        Assert.False(await ConfirmAsync(database, withdrawal, key, lostAcknowledgement ? [fault] : []));
        Assert.Equal(lostAcknowledgement, fault.Triggered);
        Assert.False(await ConfirmAsync(database, withdrawal, key));
        var requirement = await db.MailboxReviewRequirements.SingleAsync(Ct);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
        Assert.True(await db.ParticipantGroupMembers.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
        Assert.False(await db.PrivacyWithdrawalBatches.AnyAsync(Ct));
        Assert.False(await db.PrivacyWithdrawalBatchTargets.AnyAsync(Ct));
        Assert.Equal(JobStatus.Completed, (await db.Jobs.SingleAsync(Ct)).Status);
        if (withdrawal)
        {
            var challenge = await db.PrivacyWithdrawalChallenges.SingleAsync(Ct);
            Assert.NotNull(challenge.VerifiedAt);
            Assert.Empty(challenge.Email);
            Assert.Null(challenge.KeyHash);
            Assert.Null(challenge.ProtectedDeliveryKey);
            Assert.True(challenge.NormalizedEmailHash == PrivacyWithdrawalChallenge.HeldLookup(requirement.Id));
        }
        else
        {
            var request = await db.PersonalDataExportRequests.SingleAsync(Ct);
            Assert.NotNull(request.VerifiedAt);
            Assert.Empty(request.Email);
            Assert.Null(request.KeyHash);
            Assert.Null(request.ProtectedDeliveryKey);
            Assert.Equal(requirement.Id, request.MailboxReviewRequirementId);
            Assert.NotNull(request.HeldAtUtc);
        }
    }

    private sealed class LostAcknowledgement : DbTransactionInterceptor
    {
        internal bool Triggered { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Triggered = true;
            throw new InvalidOperationException("Simulated lost acknowledgement.");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACompetingMembershipCorrectionRevokesTheKeyBeforeItCanEstablishVerification(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var exam = await SeedAsync(database);
        var group = ParticipantGroup.Create("Fixture", _now);
        var original = ParticipantContact.Create(exam.FirstName, exam.LastName, Address);
        var member = group.Add(1, original, true, false, _now);
        db.ParticipantGroups.Add(group);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await IssueAsync(database, withdrawal);
        var key = await KeyAsync(database, withdrawal);
        var clock = new GroupStoreFixture(database) { Now = _now.AddSeconds(1) };
        var barrier = new BeforeConfirmation(() => clock.Store().ChangeAsync(new(new(group.Id, group.Version),
            ParticipantGroupChange.Corrected, Member: new(member.Id, member.Version),
            Contact: ParticipantContact.Create("Other", "Entry", Address), StorageAuthorized: true), Ct));
        Assert.False(await ConfirmAsync(database, withdrawal, key, barrier));
        Assert.True(barrier.Entered);
        Assert.False(await ConfirmAsync(database, withdrawal, key));
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await db.PrivacyWithdrawalChallenges.AnyAsync(c => c.VerifiedAt != null || c.KeyHash != null, Ct));
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(r => r.VerifiedAt != null || r.KeyHash != null, Ct));
        Assert.Equal(JobStatus.Cancelled, (await db.Jobs.SingleAsync(Ct)).Status);
        Assert.False(await db.PrivacyWithdrawalBatches.AnyAsync(Ct));
        Assert.True(await db.ParticipantGroupMembers.AnyAsync(Ct));
    }

    private sealed class BeforeConfirmation(Func<Task> competingWrite) : DbTransactionInterceptor
    {
        internal bool Entered { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!Entered)
            {
                Entered = true;
                await competingWrite();
            }
            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnavailableFinalCheckPreservesTheChallengeForRetryWithoutChargingAProviderAttempt(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        await SeedAsync(database);
        await IssueAsync(database, withdrawal);
        var key = await KeyAsync(database, withdrawal);
        var fault = new UnavailableReview();
        Task AttemptAsync() => DispatchAsync(database, withdrawal, null, fault);
        if (withdrawal) await Assert.ThrowsAsync<PrivacyWithdrawalEmailDeliveryException>(AttemptAsync);
        else await Assert.ThrowsAsync<PersonalDataExportEmailDeliveryException>(AttemptAsync);
        Assert.True(fault.Triggered);
        Assert.True(key == await KeyAsync(database, withdrawal));
        Assert.False(await db.PrivacyWithdrawalChallenges.AnyAsync(c => c.DeliveryAttemptCount > 0, Ct));
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(r => r.DeliveryAttemptCount > 0, Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Equal(JobStatus.Processing, await db.Jobs.Select(j => j.Status).SingleAsync(Ct));
        Assert.Equal(1, await DispatchAsync(database, withdrawal));
        Assert.True(await ConfirmAsync(database, withdrawal, key));
        Assert.False(await ConfirmAsync(database, withdrawal, key));
        if (withdrawal)
        {
            var target = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
            Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, target.Authority);
        }
        var type = withdrawal ? JobType.PrivacyWithdrawalBatch : JobType.PersonalDataExportDeliveryEmail;
        Assert.Equal(type, await db.Jobs.Where(j => j.Status == JobStatus.Pending).Select(j => j.JobType).SingleAsync(Ct));
    }

    private sealed class UnavailableReview : DbCommandInterceptor
    {
        internal bool Triggered { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(nameof(RefTestManagementContext.MailboxReviewRequirements), StringComparison.Ordinal))
            {
                Triggered = true;
                throw new InvalidOperationException("Simulated unavailable review.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<Guid> SeedRetryAsync(RefTestManagementContext db, DateTime submittedAt)
    {
        var title = RefTestTitle.Create("Fixture");
        var session = ExamSession.Create(Guid.NewGuid(), "Fixture", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), submittedAt);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, submittedAt);
        entry.RecordFailure(ExamEntryFailure.Invitation, "retry-marker",
            TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(Address)), submittedAt);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], submittedAt);
        entry.RejectMatch(submittedAt.AddHours(1), submittedAt);
        db.AddRange(title, session, entry, receipt);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        return title.Id;
    }

    [Fact]
    public async Task ExpiryOfTheOnlyRetryBeforeDispatchRetiresTheKeyEvenIfTheMailboxIsReused()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var cutoff = _now.AddMinutes(-1);
        var titleId = await SeedRetryAsync(db, cutoff.AddDays(-7));
        // Issue just before the retry cutoff. The worker's current time is still within the key lifetime.
        var clock = new GroupStoreFixture(database) { Now = cutoff.AddMinutes(-1) };
        await using (var issuer = await Audited(database).CreateDbContextAsync(Ct))
            await Withdrawal(issuer, clock).RequestAsync(Address, Ct);
        var key = await KeyAsync(database, true);
        Assert.True((await db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(Ct)).CanDeliverAt(_now));

        Assert.Equal(0, await DispatchAsync(database, true));
        var retired = await db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(Ct);
        Assert.Null(retired.KeyHash);
        Assert.Null(retired.ProtectedDeliveryKey);
        Assert.Null(retired.VerifiedAt);
        Assert.Empty(retired.Email);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));

        db.RefTests.Add(RefTest.Create(titleId, "New", "Entry", Address, 1, 15, ["q"], false, false, now: _now));
        await db.SaveChangesAsync(Ct);
        await IssueAsync(database, true);
        Assert.True(await db.PrivacyWithdrawalChallenges.AnyAsync(c => c.KeyHash != null, Ct));
        Assert.False(await ConfirmAsync(database, true, key));
        Assert.False(await db.PrivacyWithdrawalBatchTargets.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
    }

    [Fact]
    public async Task OneRetryDuringCooldownAllowsVerifiedWithdrawalOnly()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        await SeedRetryAsync(db, _now);
        await IssueAsync(database, false);
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));
        await IssueAsync(database, true);
        await IssueAsync(database, true);
        var key = await KeyAsync(database, true);
        Assert.Equal(1, await DispatchAsync(database, true));
        Assert.True(await ConfirmAsync(database, true, key));
        Assert.False(await ConfirmAsync(database, true, key));
        var stored = await db.ExamSessionEntries.SingleAsync(Ct);
        Assert.Equal(ExamEntryDisposition.Withdrawn, stored.Disposition);
        Assert.Null(stored.ProtectedMatch);
        Assert.Null(stored.EmailLookupKey);
        Assert.False(await db.PrivacyWithdrawalBatches.AnyAsync(Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
    }
}
