using System.Data;
using System.Data.Common;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RecipientCorrectionPersistenceTests
{
    private static readonly DateTime Now = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private const string Original = "original@example.invalid";
    private const string Corrected = "corrected@example.invalid";
    private readonly EphemeralDataProtectionProvider _keys = new();

    [Fact]
    public async Task DeliveredCorrectionPersistsOneAuditTransitionAndOneRequestEvenAfterResponseLoss()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        foreach (var fault in new[] { "none", "transient", "acknowledgement", "cancelled-ack" })
        {
            var attempt = await SeedAsync(database);
            var command = Edit(attempt, send: true);
            var probe = new SaveProbe(fault);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var work = Work(database, retry: fault == "transient", interceptors: fault is "acknowledgement" or "cancelled-ack"
                ? [probe, new LostAcknowledgement(fault == "cancelled-ack" ? cancellation : null)] : [probe]);

            var result = await work.ExecuteAsync(command, cancellation.Token);

            Assert.Equal(RecipientCorrectionOutcome.Requested, result.Outcome);
            // EF invokes the domain constructor when reading a row. Its temporary value
            // must never be the participant credential actually issued by the correction.
            Assert.False(result.Attempt.IssuedToken is { } token && RefTest.HashToken(token) == result.Attempt.Token);
            Assert.Equal(fault == "transient" ? 2 : 1, probe.Contexts.Distinct().Count());
            await DeniedAsync(Work(database), command, RecipientCorrectionException.Stale);
            await using var read = await database.Factory().CreateDbContextAsync(ct);
            var current = await read.RefTests.SingleAsync(r => r.Id == attempt.Id, ct);
            Assert.Equal(attempt.Version + 1, current.Version);
            Assert.Equal(Corrected, current.Email);
            Assert.True(result.Attempt.Token == current.Token && current.Token != attempt.Token);
            Assert.Null(current.PrivacyNoticeAcceptedAt);
            Assert.Null(current.InvitationSentAt);
            Assert.NotNull(current.ProtectedInvitationToken);
            var job = await read.Jobs.SingleAsync(j => j.RefTestId == attempt.Id, ct);
            Assert.Equal(JobType.InvitationEmail, job.JobType);
            Assert.Equal(JobStatus.Pending, job.Status);
            var stream = attempt.Id.ToString();
            var events = await read.AuditEvents.Where(e => e.StreamId == stream).OrderBy(e => e.Version).ToListAsync(ct);
            Assert.Equal(new[] { "RefTestCreated", "RefTestInvitationSent", "RefTestPrivacyNoticeAccepted",
                "RefTestDetailsUpdated", "RefTestTokenRegenerated" }, events.Select(e => e.Type));
            using var changes = JsonDocument.Parse(events[^2].Data!);
            var email = Assert.Single(changes.RootElement.EnumerateObject());
            Assert.Equal("email", email.Name);
            Assert.Equal(Original, email.Value.GetProperty("old").GetString());
            Assert.Equal(Corrected, email.Value.GetProperty("new").GetString());
            Assert.Null(events[^1].Data);
        }
    }

    [Fact]
    public async Task FailuresDiscardStagingAndAuditAndTheSameVersionCanBeUsedAfterRollback()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        foreach (var fault in new[] { "protect", "cancel", "save", "commit" })
        {
            var attempt = await SeedAsync(database);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var probe = new SaveProbe(fault, cancellation);
            var work = Work(database, protection: fault == "protect" ? new BrokenProtection() : null,
                interceptors: [probe]);
            Task Execute() => work.ExecuteAsync(Edit(attempt, send: true), cancellation.Token);
            if (fault == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Execute);
            else
                await Assert.ThrowsAsync<InjectedFailure>(Execute);

            await AssertUnchangedAsync(database, attempt);
            var retry = await Work(database).ExecuteAsync(Edit(attempt), ct);
            Assert.Equal(RecipientCorrectionOutcome.Revoked, retry.Outcome);
            await using var read = await database.Factory().CreateDbContextAsync(ct);
            Assert.False(await read.Jobs.AnyAsync(j => j.RefTestId == attempt.Id, ct));
            var stream = attempt.Id.ToString();
            Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.StreamId == stream &&
                e.Type == "RefTestTokenRegenerated", ct));
        }
    }

    [Fact]
    public async Task MailboxCorrectionRemovesEveryPendingEditionOnlyOnCommit()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var prior = await PrivacyNoticeTestData.PublishAsync(db, Now.AddDays(-1), "v0");
        var candidate = PrivacyNoticeTestData.Create(DateOnly.FromDateTime(Now));
        var current = await PrivacyNoticeArchive.PublishAsync(db, candidate, candidate.Digest, ct,
            new PrivacyNoticeTestData.Clock(Now.AddDays(-1)));
        var attempt = await SeedAsync(database);
        var other = RefTest.Create(attempt.TitleId, "Other", "Fixture", "other@example.invalid",
            1, 30, ["q1"], false, false, now: Now);
        db.AddRange(other,
            RefTestNoticeEvidence.Record(attempt.Id, prior.Id, "nl", NoticePurpose.Confirmation, 1, Now.AddDays(-1)),
            RefTestNoticeEvidence.Record(attempt.Id, current.Id, "fr", NoticePurpose.Confirmation, 2, Now),
            RefTestNoticeEvidence.Record(other.Id, current.Id, "fr", NoticePurpose.Confirmation, 1, Now));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var renamed = await Work(database).ExecuteAsync(Edit(attempt) with
        {
            FirstName = "Changed", Email = Original, ConfirmSameParticipant = false
        }, ct);
        Assert.Equal(2, await db.RefTestNoticeEvidence.CountAsync(e => e.RefTestId == attempt.Id, ct));
        Assert.Equal("v1", renamed.Attempt.PrivacyNoticeVersion);
        var correction = Edit(renamed.Attempt, send: true);
        var interrupted = Work(database, interceptors: [new SaveProbe("commit")]);
        await Assert.ThrowsAsync<InjectedFailure>(() => interrupted.ExecuteAsync(correction, ct));
        Assert.Equal(2, await db.RefTestNoticeEvidence.CountAsync(e => e.RefTestId == attempt.Id, ct));
        Assert.Equal("v1", await db.RefTests.Where(r => r.Id == attempt.Id).Select(r => r.PrivacyNoticeVersion).SingleAsync(ct));

        var committed = await Work(database).ExecuteAsync(correction, ct);
        Assert.Null(committed.Attempt.PrivacyNoticeAcceptedAt);
        Assert.Null(committed.Attempt.PrivacyNoticeVersion);
        Assert.True(committed.Attempt.Token != attempt.Token);
        Assert.Equal(other.Id, (await db.RefTestNoticeEvidence.SingleAsync(ct)).RefTestId);
        Assert.Equal(2, await db.PrivacyNoticeEditions.CountAsync(ct));
    }

    [Fact]
    public async Task BoundNoticeProofContradictingAnUnstartedHistoryRequiresPrivateReview()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        PrivacyNoticeMigrationTests.AssertProvider(database.Db);
        var edition = await PrivacyNoticeTestData.PublishAsync(database.Db, Now);
        var attempt = await SeedAsync(database);
        var proof = RefTestNoticeEvidence.Record(attempt.Id, edition.Id, "de", NoticePurpose.Confirmation, 1, Now);
        proof.BindStart(Now);
        database.Db.Add(proof);
        await database.Db.SaveChangesAsync(ct);
        await DeniedAsync(Work(database), Edit(attempt), RecipientCorrectionException.Review);
        await AssertUnchangedAsync(database, attempt);
        Assert.Equal(proof.Id, (await database.Db.RefTestNoticeEvidence.AsNoTracking().SingleAsync(ct)).Id);
    }

    [Fact]
    public async Task MissingAmbiguousAndArchivedResetHistoryBlocksReassignment()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        foreach (var history in new[] { "missing", "gap", "unknown", "soft", "hard", "truncated" })
        {
            var attempt = await SeedAsync(database, history == "truncated" ? "soft" : history);
            var stream = attempt.Id.ToString();
            var events = database.Db.AuditEvents.Where(e => e.StreamId == stream);
            if (history is "missing" or "gap")
            {
                var version = history == "missing" ? 1L : 2L;
                Assert.Equal(1, await events.Where(e => e.Version == version).ExecuteDeleteAsync(ct));
            }
            else if (history == "truncated")
                Assert.True(await events.Where(e => e.Version >= 3).ExecuteDeleteAsync(ct) > 0);
            else if (history == "unknown")
                Assert.Equal(1, await events.Where(e => e.Version == 2).ExecuteUpdateAsync(
                    set => set.SetProperty(e => e.Type, "HistoricalEventWithoutKnownMeaning"), ct));
            else
            {
                Assert.Null(attempt.StartedAt);
                Assert.Null(attempt.CompletedAt);
                await events.Where(e => e.Version > 3).ExecuteUpdateAsync(set => set
                    .SetProperty(e => e.IsArchived, true)
                    .SetProperty(e => e.RedactedAt, Now)
                    .SetProperty(e => e.Data, (string?)null), ct);
            }

            await DeniedAsync(Work(database), Edit(attempt), RecipientCorrectionException.Review);
            await AssertUnchangedAsync(database, attempt);
        }
    }

    [Fact]
    public async Task AnOverlappingStartApprovalOrEditCanHaveOnlyOneWinner()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        foreach (var action in new[] { "start", "approve", "edit" })
        {
            foreach (var correctionFirst in new[] { false, true })
            {
                var attempt = await SeedAsync(database, action == "approve" ? "approval" : "pending");
                await using var rival = await database.Factory(Audit()).CreateDbContextAsync(ct);
                var original = await rival.RefTests.SingleAsync(r => r.Id == attempt.Id, ct);
                if (action == "approve") original.Approve(Now);
                else if (action == "start") original.Start("v1", Now);
                else original.UpdateBasicDetails("Other", original.LastName, original.Email);
                if (correctionFirst)
                {
                    await Work(database).ExecuteAsync(Edit(attempt), ct);
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => rival.SaveChangesAsync(ct));
                }
                else
                {
                    var competing = new BeforeTransaction(() => rival.SaveChangesAsync(ct));
                    await DeniedAsync(Work(database, interceptors: [competing]), Edit(attempt),
                        RecipientCorrectionException.Stale);
                }
                await using var read = await database.Factory().CreateDbContextAsync(ct);
                var current = await read.RefTests.SingleAsync(r => r.Id == attempt.Id, ct);
                Assert.Equal(attempt.Version + 1, current.Version);
                Assert.Equal(correctionFirst ? Corrected : Original, current.Email);
                Assert.Equal(correctionFirst ? attempt.Status : original.Status, current.Status);
                Assert.Equal(correctionFirst, current.Token != attempt.Token);
                Assert.False(await read.Jobs.AnyAsync(j => j.RefTestId == attempt.Id, ct));
            }
        }
    }

    [Fact]
    public async Task ConfirmationAndDeliveryAreIndependentOfVersionAndLifecycleChecks()
    {
        var ct = Cancellation;
        await using var database = await OpenAsync();
        var work = Work(database);
        var attempt = await SeedAsync(database);
        var edit = Edit(attempt);
        await DeniedAsync(work, edit with { ExpectedVersion = null }, RecipientCorrectionException.Stale);
        await DeniedAsync(work, edit with { ConfirmSameParticipant = false }, RecipientCorrectionException.Confirmation);
        await DeniedAsync(work, edit with { Email = Original, ResendInvitation = true }, RecipientCorrectionException.Unavailable);
        await AssertUnchangedAsync(database, attempt);
        var renamed = await work.ExecuteAsync(edit with
        {
            FirstName = "Changed", Email = " ORIGINAL@example.invalid ", ConfirmSameParticipant = false
        }, ct);
        Assert.Equal(RecipientCorrectionOutcome.Unchanged, renamed.Outcome);
        Assert.True(renamed.Attempt.Token == attempt.Token);
        Assert.Equal(Original, renamed.Attempt.Email);
        Assert.Equal(attempt.InvitationSentAt, renamed.Attempt.InvitationSentAt);
        Assert.Equal(attempt.PrivacyNoticeAcceptedAt, renamed.Attempt.PrivacyNoticeAcceptedAt);

        foreach (var state in new[] { "approval", "rejected", "expired" })
        {
            var constrained = await SeedAsync(database, state);
            await DeniedAsync(work, Edit(constrained, send: true), RecipientCorrectionException.Unavailable);
            var result = await work.ExecuteAsync(Edit(constrained), ct);
            Assert.Equal(state == "expired" ? RecipientCorrectionOutcome.Ineligible :
                RecipientCorrectionOutcome.AwaitingApproval, result.Outcome);
            Assert.Equal(constrained.Status, result.Attempt.Status);
            Assert.False(constrained.Token == result.Attempt.Token);
            Assert.Null(result.Attempt.InvitationSentAt);
        }
        Assert.False(await database.Db.Jobs.AnyAsync(ct));
    }

    private static async Task<TemplateDatabase> OpenAsync()
    {
        var database = await TemplateDatabase.OpenAsync(Cancellation, concurrent: true);
        try
        {
            var provider = (Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite") switch
            {
                "SQLite" => "Microsoft.EntityFrameworkCore.Sqlite",
                "SqlServer" => "Microsoft.EntityFrameworkCore.SqlServer",
                "PostgreSQL" => "Npgsql.EntityFrameworkCore.PostgreSQL",
                "MySQL" => "MySql.EntityFrameworkCore",
                _ => throw new InvalidOperationException("Unknown test provider.")
            };
            var schema = database.Db.Database;
            Assert.Equal(provider, schema.ProviderName);
            var migrations = schema.GetMigrations().ToArray();
            Assert.NotEmpty(migrations);
            Assert.Equal(migrations, await schema.GetAppliedMigrationsAsync(Cancellation));
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static AuditSaveChangesInterceptor Audit() =>
        new(new HttpContextAccessor(), new AuditLogOptions().ExcludeEntity<Job>().ExcludeEntity<MailDispatchReceipt>());

    private static async Task<RefTest> SeedAsync(TemplateDatabase database, string state = "pending")
    {
        await using var db = await database.Factory(Audit()).CreateDbContextAsync(Cancellation);
        var title = RefTestTitle.Create($"Correction {Guid.NewGuid():N}");
        db.RefTestTitles.Add(title);
        var approval = state is "approval" or "rejected";
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", Original, 1, 30, ["q1"], true, false,
            requiresApproval: approval, now: Now);
        db.RefTests.Add(attempt);
        if (!approval)
        {
            attempt.SendInvitation(Now);
            attempt.AcceptPrivacyNotice("v1", Now);
        }
        if (state == "rejected") attempt.Reject("Review required");
        if (state == "expired") attempt.Expire(Now);
        await db.SaveChangesAsync(Cancellation);
        if (state is "soft" or "hard")
        {
            attempt.Start("v1", Now);
            if (state == "hard")
                attempt.Complete(1, 1, 1, 100, [], [], [], now: Now);
            await db.SaveChangesAsync(Cancellation);
            if (state == "hard") attempt.HardReset(Now);
            else attempt.SoftReset();
            await db.SaveChangesAsync(Cancellation);
        }
        return attempt;
    }

    private static RecipientCorrection Edit(RefTest attempt, bool send = false) =>
        new(attempt.Id, attempt.FirstName, attempt.LastName, Corrected, attempt.Version, true, send);

    private EfRecipientCorrectionUnitOfWork Work(TemplateDatabase database, bool retry = false,
        IRefTestInvitationTokenProtection? protection = null, params IInterceptor[] interceptors)
    {
        IInterceptor[] all = [Audit(), .. interceptors];
        var options = new DbContextOptionsBuilder<RefTestManagementContext>(database.Options).AddInterceptors(all);
        if (retry)
            options.ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>();
        return new(new SettingsTestFactory(() => new RefTestManagementContext(options.Options)),
            protection ?? new RefTestInvitationTokenProtection(_keys), _keys, new Clock(), new(), new());
    }

    private static async Task DeniedAsync(EfRecipientCorrectionUnitOfWork work, RecipientCorrection command, string code)
    {
        var failure = await Assert.ThrowsAsync<RecipientCorrectionException>(() =>
            work.ExecuteAsync(command, Cancellation));
        Assert.Equal(code, failure.Code);
    }

    private static async Task AssertUnchangedAsync(TemplateDatabase database, RefTest attempt)
    {
        var ct = Cancellation;
        await using var read = await database.Factory().CreateDbContextAsync(ct);
        var stored = await read.RefTests.SingleAsync(r => r.Id == attempt.Id, ct);
        Assert.Equal(attempt.Version, stored.Version);
        Assert.Equal(Original, stored.Email);
        Assert.True(attempt.Token == stored.Token);
        Assert.Equal(attempt.PrivacyNoticeAcceptedAt, stored.PrivacyNoticeAcceptedAt);
        Assert.Equal(attempt.InvitationSentAt, stored.InvitationSentAt);
        Assert.False(await read.Jobs.AnyAsync(j => j.RefTestId == attempt.Id, ct));
        var stream = attempt.Id.ToString();
        Assert.False(await read.AuditEvents.AnyAsync(e => e.StreamId == stream &&
            (e.Type == "RefTestDetailsUpdated" || e.Type == "RefTestTokenRegenerated"), ct));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class InjectedFailure : Exception { }

    private sealed class BrokenProtection : IRefTestInvitationTokenProtection
    {
        public string Protect(string token) => throw new InjectedFailure();
        public string Unprotect(string protectedToken) => throw new NotSupportedException();
    }

    private sealed class SaveProbe(string fault, CancellationTokenSource? cancellation = null) : SaveChangesInterceptor
    {
        public List<Guid> Contexts { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = Assert.IsType<RefTestManagementContext>(eventData.Context);
            Assert.Equal(IsolationLevel.Serializable, db.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel);
            Assert.Single(db.ChangeTracker.Entries<Job>(), e => e.State == EntityState.Added);
            Contexts.Add(db.ContextId.InstanceId);
            if (fault == "cancel")
            {
                cancellation!.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (fault == "save") throw new InjectedFailure();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (fault == "commit") throw new InjectedFailure();
            if (fault == "transient" && Contexts.Count == 1) throw new TimeoutException();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class BeforeTransaction(Func<Task> competingWrite) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await competingWrite();
            return result;
        }
    }

    private sealed class LostAcknowledgement(CancellationTokenSource? cancellation) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            cancellation?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new DbUpdateException("Lost acknowledgement.");
        }
    }

    private sealed class RetryOnceFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnce(dependencies);
        private sealed class RetryOnce(ExecutionStrategyDependencies dependencies)
            : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
        {
            protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
        }
    }
}
