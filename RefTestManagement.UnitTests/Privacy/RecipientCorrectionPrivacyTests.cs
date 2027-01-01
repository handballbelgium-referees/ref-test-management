using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RecipientCorrectionPrivacyTests
{
    private const string Original = "first@example.invalid";
    private const string Corrected = "next@example.invalid";
    private const string Lookalike = "néxt@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly DateTime _now = DateTime.UtcNow;

    private static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database,
        params IInterceptor[] interceptors) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]);

    private async Task<RefTest> SeedAsync(TemplateDatabase database)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        var provider = (Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite") switch
        {
            "SQLite" => "Microsoft.EntityFrameworkCore.Sqlite",
            "SqlServer" => "Microsoft.EntityFrameworkCore.SqlServer",
            "PostgreSQL" => "Npgsql.EntityFrameworkCore.PostgreSQL",
            "MySQL" => "MySql.EntityFrameworkCore",
            _ => throw new InvalidOperationException("Unknown test provider.")
        };
        Assert.Equal(provider, db.Database.ProviderName);
        var migrations = db.Database.GetMigrations().ToArray();
        Assert.NotEmpty(migrations);
        Assert.Equal(migrations, await db.Database.GetAppliedMigrationsAsync(Ct));

        var title = RefTestTitle.Create("Privacy test");
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", Original, 1, 30, ["q1"], false, false, now: _now);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        return attempt;
    }

    private Task<RecipientCorrectionResult> CorrectAsync(TemplateDatabase database, RefTest attempt,
        params IInterceptor[] interceptors) =>
        new EfRecipientCorrectionUnitOfWork(Audited(database, interceptors), new RefTestInvitationTokenProtection(_keys),
            _keys, TimeProvider.System, new(), new()).ExecuteAsync(
            new RecipientCorrection(attempt.Id, attempt.FirstName, attempt.LastName, Corrected, attempt.Version,
                true, false), Ct);

    private async Task AssertPrivateConflictAsync(TemplateDatabase database, RefTest attempt,
        params IInterceptor[] interceptors)
    {
        var error = await Assert.ThrowsAsync<RecipientCorrectionException>(() =>
            CorrectAsync(database, attempt, interceptors));
        Assert.Equal(RecipientCorrectionException.Review, error.Code);
        await using var db = await database.Factory().CreateDbContextAsync(Ct);
        var saved = await db.RefTests.SingleAsync(Ct);
        Assert.True(saved.Token == attempt.Token && saved.Email == Original);
        Assert.Equal(attempt.Version, saved.Version);
    }

    private PersonalDataExportRequest Export(string email, bool verified = false)
    {
        var key = TokenService.GenerateBase64Url(32);
        var export = PersonalDataExportRequest.Create(email, key, new PersonalDataExportKeyProtection(_keys).Protect(key),
            _now.AddMinutes(-1), _now.AddHours(1));
        if (verified) Assert.True(export.TryConfirm(key, _now));
        return export;
    }

    private PrivacyWithdrawalChallenge Withdrawal(string email, bool verified = false)
    {
        var key = TokenService.GenerateBase64Url(32);
        var hash = PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(email));
        var challenge = PrivacyWithdrawalChallenge.Create(email, hash, key, new PersonalDataExportKeyProtection(_keys).Protect(key),
            _now.AddMinutes(-1), _now.AddHours(1), 1);
        if (verified) Assert.True(challenge.TryConfirm(key, _now));
        return challenge;
    }

    private static Job Mail(JobType type, IJobPayload payload) =>
        Job.Create(type, JsonSerializer.Serialize(payload, payload.GetType(), JsonSerializerOptions.Web));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectionObservesOldAndNewMailboxesIndependentlyEvenWithoutAPrivacyRequest(bool priorConflict)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var attempt = await SeedAsync(database);
        var affected = priorConflict ? Original : Corrected;
        var unrelated = priorConflict ? Corrected : Original;
        var group = ParticipantGroup.Create("Fixture", _now);
        group.Add(1, ParticipantContact.Create("Other", "Entry", affected), true, false, _now);
        database.Db.Add(group);
        await database.Db.SaveChangesAsync(Ct);
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(Ct));

        var saved = await CorrectAsync(database, attempt);
        Assert.Equal(RecipientCorrectionOutcome.Revoked, saved.Outcome);
        Assert.True(saved.Attempt.Token != attempt.Token);
        var disputed = await MailboxReviewService.InspectAsync(database.Db, affected, Ct);
        Assert.NotNull(disputed.RequirementId);
        Assert.Equal(!priorConflict, disputed.Conflict);
        Assert.False((await MailboxReviewService.InspectAsync(database.Db, unrelated, Ct)).RequiresReview);
        Assert.Equal(1, await database.Db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameAddressNameEditOnlyCreatesReviewWhenAnotherRetainedIdentityConflicts(bool secondRecord)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var attempt = await SeedAsync(database);
        if (secondRecord)
        {
            var group = ParticipantGroup.Create("Fixture", _now);
            group.Add(1, ParticipantContact.Create(attempt.FirstName, attempt.LastName, Original), true, false, _now);
            database.Db.Add(group);
            await database.Db.SaveChangesAsync(Ct);
        }
        var work = new EfRecipientCorrectionUnitOfWork(Audited(database), new RefTestInvitationTokenProtection(_keys),
            _keys, TimeProvider.System, new(), new());
        var saved = await work.ExecuteAsync(new(attempt.Id, "Changed", attempt.LastName, Original,
            attempt.Version, false, false), Ct);
        Assert.Equal(RecipientCorrectionOutcome.Unchanged, saved.Outcome);
        Assert.True(saved.Attempt.Token == attempt.Token);
        var decision = await MailboxReviewService.InspectAsync(database.Db, Original, Ct);
        Assert.Equal(secondRecord, decision.Conflict);
        Assert.Equal(secondRecord, decision.RequirementId.HasValue);
    }

    [Fact]
    public async Task CorrectionRetiresOnlyUnverifiedChallengesAndTheirExactJobsOnBothMailboxes()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        var seed = database.Db;
        var cancelled = new List<Guid>();
        foreach (var address in new[] { " FIRST@example.invalid ", "NEXT@example.invalid", Lookalike })
        {
            var export = Export(address);
            var withdrawal = Withdrawal(address);
            var exportJob = Mail(JobType.PersonalDataExportChallengeEmail,
                new PersonalDataExportChallengeEmailPayload(export.Id));
            var withdrawalJob = Mail(JobType.PrivacyWithdrawalChallengeEmail,
                new PrivacyWithdrawalChallengeEmailPayload(withdrawal.Id));
            withdrawalJob.MarkAsProcessing(TimeSpan.FromMinutes(2), _now);
            seed.AddRange(export, withdrawal, exportJob, withdrawalJob);
            if (address == Lookalike) continue;
            var staleDelivery = Mail(JobType.PersonalDataExportDeliveryEmail,
                new PersonalDataExportDeliveryEmailPayload(export.Id));
            seed.Add(staleDelivery);
            cancelled.AddRange([exportJob.Id, withdrawalJob.Id, staleDelivery.Id]);
        }
        var completed = Export(Corrected, verified: true);
        Assert.True(completed.MarkPersonalDataExportDelivered(_now, 1));
        var independent = Export(Lookalike, verified: true);
        var delivery = Mail(JobType.PersonalDataExportDeliveryEmail, new PersonalDataExportDeliveryEmailPayload(independent.Id));
        var unrelated = Job.Create(JobType.PrivacyWithdrawalChallengeEmail, "{");
        var consumed = Withdrawal(Original, verified: true);
        seed.AddRange(completed, independent, delivery, unrelated, consumed);
        await seed.SaveChangesAsync(Ct);

        await CorrectAsync(database, attempt);

        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        var jobs = await check.Jobs.ToListAsync(Ct);
        var retired = jobs.Where(j => j.Status == JobStatus.Cancelled).ToList();
        Assert.Equal(cancelled.Order(), retired.Select(j => j.Id).Order());
        Assert.All(retired, j =>
        {
            Assert.Empty(j.Payload);
            Assert.Null(j.LockedUntil);
            Assert.Equal("Participant contact corrected", j.ErrorMessage);
        });
        Assert.Equal(JobStatus.Pending, jobs.Single(j => j.Id == delivery.Id).Status);
        Assert.Equal(JobStatus.Pending, jobs.Single(j => j.Id == unrelated.Id).Status);
        var exports = await check.PersonalDataExportRequests.ToListAsync(Ct);
        Assert.Equal(2, exports.Count(e => e.Email == Lookalike));
        Assert.Equal(2, exports.Count(e => e.VerifiedAt == null && e.Email.Length == 0 &&
            e.KeyHash == null && e.ProtectedDeliveryKey == null));
        var challenges = await check.PrivacyWithdrawalChallenges.ToListAsync(Ct);
        Assert.Single(challenges, c => c.Email == Lookalike && c.IsPendingAt(_now));
        Assert.NotNull(challenges.Single(c => c.Id == consumed.Id).VerifiedAt);
        Assert.Equal(2, challenges.Count(c => c.VerifiedAt == null && c.Email.Length == 0 &&
            c.KeyHash == null && c.ProtectedDeliveryKey == null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedExportBlocksBothMailboxTransitionsEvenDuringLeaseOrRetry(bool lease)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        var export = Export(lease ? Original.ToUpperInvariant() : $" {Corrected} ", verified: true);
        Assert.True(export.TryStartPersonalDataExportDelivery(_now, TimeSpan.FromMinutes(10), false));
        if (!lease)
            Assert.True(export.MarkPersonalDataExportDeliveryFailed(_now,
                PersonalDataExportDeliveryFailureCode.DeliveryFailed, false));
        var delivery = Mail(JobType.PersonalDataExportDeliveryEmail, new PersonalDataExportDeliveryEmailPayload(export.Id));
        if (lease) delivery.MarkAsProcessing(TimeSpan.FromMinutes(10), _now);
        var other = Withdrawal(lease ? Corrected : Original);
        database.Db.AddRange(export, delivery, other);
        await database.Db.SaveChangesAsync(Ct);

        await AssertPrivateConflictAsync(database, attempt);

        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        var owed = await check.PersonalDataExportRequests.SingleAsync(Ct);
        Assert.NotNull(owed.VerifiedAt);
        Assert.True(owed.Email == export.Email);
        Assert.Equal(lease, owed.LastDeliveryAttemptAt.HasValue);
        Assert.Equal(delivery.Status, (await check.Jobs.SingleAsync(Ct)).Status);
        Assert.True((await check.PrivacyWithdrawalChallenges.SingleAsync(Ct)).IsPendingAt(_now));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PrivateObligationStillBlocksCorrectionAfterItsRecipientIsCleared(bool original, bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var attempt = await SeedAsync(database);
        var address = original ? Original : Corrected;
        var review = MailboxReviewRequirement.Raise(TokenService.HashBytes(
            PrivacyWithdrawalChallenge.NormalizeEmail(address)), MailboxReviewReason.Dispute, _now);
        var db = database.Db;
        db.Add(review);
        if (withdrawal)
        {
            var challenge = Withdrawal(address, verified: true);
            challenge.HoldVerifiedRequest(review.Id);
            db.Add(challenge);
        }
        else
        {
            var request = Export(address, verified: true);
            Assert.True(request.HoldForReview(review.Id, _now));
            db.Add(request);
        }
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await AssertPrivateConflictAsync(database, attempt);
        if (withdrawal)
        {
            var pending = await db.PrivacyWithdrawalChallenges.SingleAsync(Ct);
            Assert.Empty(pending.Email);
            Assert.True(pending.MarkPrivatelyHandled(review.Id));
        }
        else
        {
            var pending = await db.PersonalDataExportRequests.SingleAsync(Ct);
            Assert.Empty(pending.Email);
            Assert.Equal(review.Id, pending.MailboxReviewRequirementId);
            Assert.True(pending.MarkPrivatelyHandled(_now));
        }
        await db.SaveChangesAsync(Ct);
        // A review requirement alone must not obstruct the ordinary staff correction.
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        var corrected = await CorrectAsync(database, attempt);
        Assert.True(corrected.Attempt.Email == Corrected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(PrivacyWithdrawalBatchTarget.MaximumAttempts)]
    public async Task UnresolvedWithdrawalBlocksEvenAfterTheBatchHasExhaustedRetries(int failures)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        var batch = PrivacyWithdrawalBatch.Create(_now.AddDays(-1), 1);
        var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, attempt.Id);
        for (var i = 1; i <= failures; i++)
        {
            var time = _now.AddHours(i - failures);
            Assert.True(target.TryStartAttempt(time));
            Assert.True(target.RecordProcessingFailure(time));
        }
        if (target.RetryExhaustedAt.HasValue)
            Assert.True(batch.MarkCompleted(_now, 1));
        database.Db.AddRange(batch, target, Export(Original));
        await database.Db.SaveChangesAsync(Ct);

        await AssertPrivateConflictAsync(database, attempt);

        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        var saved = await check.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.Equal(failures, saved.AttemptCount);
        Assert.Null(saved.CompletedAt);
        Assert.Equal(failures == PrivacyWithdrawalBatchTarget.MaximumAttempts, saved.RetryExhaustedAt.HasValue);
        Assert.True((await check.PersonalDataExportRequests.SingleAsync(Ct)).CanDeliverAt(_now));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AConfirmedRequestSurvivesOrTheCorrectionRetiresTheChallenge(
        bool withdrawal, bool confirmationFirst)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        await IssueAsync(database, withdrawal, Original);
        var challenge = await ChallengeAsync(database, withdrawal);
        if (confirmationFirst)
        {
            var gate = new BeforeTransaction(async () => Assert.True(await ConfirmAsync(database, withdrawal, challenge)));
            await AssertPrivateConflictAsync(database, attempt, gate);
        }
        else
        {
            var gate = new BeforeTransaction(() => CorrectAsync(database, attempt));
            Assert.False(await ConfirmAsync(database, withdrawal, challenge, gate));
        }

        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        Assert.True((await check.RefTests.SingleAsync(Ct)).Email == (confirmationFirst ? Original : Corrected));
        var type = withdrawal ? JobType.PrivacyWithdrawalBatch : JobType.PersonalDataExportDeliveryEmail;
        Assert.Equal(confirmationFirst, await check.Jobs.AnyAsync(j => j.JobType == type && j.Status == JobStatus.Pending, Ct));
        if (withdrawal)
            Assert.Equal(confirmationFirst, await check.PrivacyWithdrawalBatchTargets
                .AnyAsync(t => t.RefTestId == attempt.Id && t.CompletedAt == null, Ct));
        else
            Assert.Equal(confirmationFirst, (await check.PersonalDataExportRequests.SingleAsync(Ct)).VerifiedAt.HasValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestStartingBeforeCorrectionMustCheckEligibilityInItsOwnTransaction(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        await IssueAsync(database, withdrawal, Original, new BeforeTransaction(() => CorrectAsync(database, attempt)));
        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        Assert.True((await check.RefTests.SingleAsync(Ct)).Email == Corrected);
        Assert.False(await check.Jobs.AnyAsync(Ct));
        await IssueAsync(database, withdrawal, Corrected);
        Assert.Equal(JobStatus.Pending, (await check.Jobs.SingleAsync(Ct)).Status);
        Assert.True(await ConfirmAsync(database, withdrawal, await ChallengeAsync(database, withdrawal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectionBetweenChallengeRenderAndHandoffStopsDeliveryAndConfirmation(bool withdrawal)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var attempt = await SeedAsync(database);
        await IssueAsync(database, withdrawal, Original);
        var challenge = await ChallengeAsync(database, withdrawal);
        await using var worker = await database.Factory().CreateDbContextAsync(Ct);
        var job = await worker.Jobs.SingleAsync(Ct);
        job.MarkAsProcessing(TimeSpan.FromMinutes(2), _now);
        await worker.SaveChangesAsync(Ct);
        bool? submitted = null;
        var email = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)email).Call = (_, args) =>
            RenderAsync((Func<CancellationToken, Task<bool>>)args[3]!);
        async Task<bool> RenderAsync(Func<CancellationToken, Task<bool>> canSend)
        {
            Assert.True(await canSend(Ct));
            await CorrectAsync(database, attempt);
            submitted = await canSend(Ct);
            return submitted.Value;
        }

        var protection = new PersonalDataExportKeyProtection(_keys);
        IJobHandler handler = withdrawal
            ? new PrivacyWithdrawalChallengeEmailJobHandler(worker, email, protection, new(),
                NullLogger<PrivacyWithdrawalChallengeEmailJobHandler>.Instance)
            : new PersonalDataExportChallengeEmailJobHandler(worker, email, protection,
                NullLogger<PersonalDataExportChallengeEmailJobHandler>.Instance);
        await handler.HandleAsync(job, Ct);

        Assert.False(submitted);
        Assert.False(await ConfirmAsync(database, withdrawal, challenge));
        await using var check = await database.Factory().CreateDbContextAsync(Ct);
        Assert.Equal(JobStatus.Cancelled, (await check.Jobs.SingleAsync(Ct)).Status);
    }

    private JobEnqueueService Queue(RefTestManagementContext db) =>
        new(db, new RefTestInvitationTokenProtection(_keys), NullLogger<JobEnqueueService>.Instance);

    private PersonalDataExportRequestService Exports(RefTestManagementContext db) =>
        new(db, Queue(db), new PersonalDataExportKeyProtection(_keys), new(),
            NullLogger<PersonalDataExportRequestService>.Instance);

    private PrivacyWithdrawalRequestService Withdrawals(RefTestManagementContext db) =>
        new(db, Queue(db), new PersonalDataExportKeyProtection(_keys),
            new RefTestSessionTokenService(_keys, TimeProvider.System), new(), new(),
            NullLogger<PrivacyWithdrawalRequestService>.Instance);

    private async Task IssueAsync(TemplateDatabase database, bool withdrawal, string address,
        params IInterceptor[] interceptors)
    {
        await using var db = await Audited(database, interceptors).CreateDbContextAsync(Ct);
        if (withdrawal)
            await Withdrawals(db).RequestAsync(address, Ct);
        else
            await Exports(db).RequestAsync(address, Ct);
    }

    private async Task<string> ChallengeAsync(TemplateDatabase database, bool withdrawal)
    {
        await using var db = await database.Factory().CreateDbContextAsync(Ct);
        var copy = withdrawal
            ? (await db.PrivacyWithdrawalChallenges.SingleAsync(Ct)).ProtectedDeliveryKey
            : (await db.PersonalDataExportRequests.SingleAsync(Ct)).ProtectedDeliveryKey;
        Assert.NotNull(copy);
        return new PersonalDataExportKeyProtection(_keys).Unprotect(copy);
    }

    private async Task<bool> ConfirmAsync(TemplateDatabase database, bool withdrawal, string key,
        params IInterceptor[] interceptors)
    {
        await using var db = await Audited(database, interceptors).CreateDbContextAsync(Ct);
        return withdrawal
            ? await Withdrawals(db).ConfirmAsync(key, Ct)
            : await Exports(db).ConfirmAsync(key, Ct);
    }

    // Let the competing writer commit immediately before the operation starts its serializable read.
    private sealed class BeforeTransaction(Func<Task> winner) : DbTransactionInterceptor
    {
        private bool _entered;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_entered)
            {
                _entered = true;
                await winner();
            }
            return result;
        }
    }
}
