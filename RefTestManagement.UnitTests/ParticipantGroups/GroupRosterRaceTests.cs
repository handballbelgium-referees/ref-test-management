using System.Data;
using System.Data.Common;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class GroupRosterRaceTests
{
    private static readonly ParticipantContact Contact =
        ParticipantContact.Create("Synthetic", "Source", "roster@example.invalid");

    // Interleave after final authorization but before SQLite takes its writer lock.
    private sealed class BeforeTransaction(Func<CancellationToken, Task> competingWrite) : DbTransactionInterceptor
    {
        internal int Calls { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(IsolationLevel.Serializable, eventData.IsolationLevel);
            await competingWrite(cancellationToken);
            Calls++;
            return result;
        }
    }

    private sealed class AfterSave(Action fault) : SaveChangesInterceptor
    {
        internal int Calls { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Assert.NotNull(eventData.Context!.Database.CurrentTransaction);
            fault();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LostAcknowledgement : DbTransactionInterceptor
    {
        internal int Calls { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new DbUpdateException("Lost commit acknowledgement.");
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

    private sealed class Fixture(TemplateDatabase database, bool inSession, bool retry = false)
    {
        internal GroupStoreFixture Clock { get; } = new(database);
        internal Guid RequestId { get; } = Guid.NewGuid();
        internal int Prepared { get; private set; }
        internal int Reauthorized { get; private set; }
        private readonly Guid _rowKey = Guid.NewGuid();
        private readonly EphemeralDataProtectionProvider _provider = new();

        private IDbContextFactory<RefTestManagementContext> Factory(params IInterceptor[] interceptors)
        {
            IInterceptor[] all = [new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
                .. interceptors];
            if (!retry) return database.Factory(all);
            var options = new DbContextOptionsBuilder<RefTestManagementContext>(database.Options)
                .AddInterceptors(all).ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>().Options;
            return new SettingsTestFactory(() => new RefTestManagementContext(options));
        }

        internal async Task<GroupRosterBinding> SourceAsync(CancellationToken ct)
        {
            var store = Clock.Store();
            var group = await store.CreateAsync($"Source {RequestId:N}", ct);
            group = await store.ChangeAsync(new(new(group.Id, group.Version), Added,
                Contact: Contact, StorageAuthorized: true), ct);
            var member = Assert.Single(group.Members);
            return new(inSession ? new(RowKey: _rowKey) : new(0), new(group.Id, group.Version),
                new(member.Id, member.Version));
        }

        internal async Task<Func<CancellationToken, Task>> RequestWithdrawalAsync(CancellationToken ct)
        {
            PrivacyWithdrawalRequestService Service(RefTestManagementContext db) =>
                new(db, Jobs(db), new PersonalDataExportKeyProtection(_provider),
                    new RefTestSessionTokenService(_provider, Clock), new PrivacyChallengeConfiguration(),
                    new BackgroundJobConfiguration(), NullLogger<PrivacyWithdrawalRequestService>.Instance, Clock);

            await using var issuing = await Factory().CreateDbContextAsync(ct);
            await Service(issuing).RequestAsync(Contact.Email, ct);
            var protectedKey = await issuing.PrivacyWithdrawalChallenges.AsNoTracking()
                .Where(c => c.KeyHash != null).Select(c => c.ProtectedDeliveryKey).SingleAsync(ct);
            var key = new PersonalDataExportKeyProtection(_provider).Unprotect(Assert.IsType<string>(protectedKey));
            return async token =>
            {
                await using var confirming = await Factory().CreateDbContextAsync(token);
                Assert.True(await Service(confirming).ConfirmAsync(key, token));
            };
        }

        private JobEnqueueService Jobs(RefTestManagementContext db) =>
            new(db, new RefTestInvitationTokenProtection(_provider), NullLogger<JobEnqueueService>.Instance, Clock);

        internal async Task<ExamSessionSubmission?> SubmitAsync(GroupRosterBinding binding, CancellationToken ct,
            IInterceptor? interceptor = null, int? revokeAt = null)
        {
            var factory = interceptor is null ? Factory() : Factory(interceptor);
            await using var db = await factory.CreateDbContextAsync(ct);
            var jobs = Jobs(db);
            await using var sessionWork = inSession ? new EfExamSessionUnitOfWork(factory, jobs, Clock) : null;
            var work = sessionWork?.RefTests ?? new EfRefTestUnitOfWork(db, jobs, Clock);
            var guard = Assert.IsAssignableFrom<IGroupRosterAdmission>((object?)sessionWork ?? work);
            await guard.PrepareGroupRosterAsync(new([binding]), _ =>
            {
                Reauthorized++;
                if (Reauthorized == revokeAt) throw new GroupRosterException(GroupRosterException.Unavailable);
                return Task.CompletedTask;
            }, ct);
            Prepared++;
            const string name = "Reviewed exam";
            var title = sessionWork is null
                ? await EfExamSessionUnitOfWork.ResolveOrStageTitleAsync(db, null, name, ct)
                : await sessionWork.ResolveTitleAsync(null, name, ct);
            var now = Clock.Now;
            var scoring = RefTestScoringPolicy.Confirm(new(), now);
            var publication = RefTestPublicationDefaults.Freeze(inSession, now);
            // The edited row has different contact details from its reviewed source.
            var exam = RefTest.Create(title.Id, "Edited", "Row", "edited@example.invalid", 1, 15, ["q1"],
                true, false, requiresApproval: false, now: now, scoringPolicy: scoring);
            await work.StageInvitationEmailAsync(exam, null, ct);
            work.AddRefTests([exam]);
            if (sessionWork is null)
            {
                exam.FreezePublication(publication);
                await work.SaveChangesAsync(ct);
                return null;
            }

            var session = ExamSession.Create(RequestId, "Sitting", title.Id,
                new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q1"],
                    true, false, null, scoringPolicy: scoring, publicationPolicy: publication), now);
            var entry = session.AddEntry(RequestId, _rowKey, 1, now);
            entry.LinkAttempt(exam, now);
            exam.FreezePublication(publication);
            var receipt = session.ConfirmSubmission(RequestId, ExamSessionOperation.Create, [entry], now);
            return await sessionWork.CommitAsync(session, receipt, [entry], ct);
        }
    }

    private static async Task AssertEffectsAsync(TemplateDatabase database, bool inSession, int count,
        CancellationToken ct)
    {
        var db = database.Db;
        var sessions = inSession ? count : 0;
        Assert.Equal(count, await db.RefTestTitles.CountAsync(ct));
        Assert.Equal(count, await db.RefTests.CountAsync(ct));
        Assert.Equal(count, await db.Jobs.CountAsync(job => job.JobType == JobType.InvitationEmail, ct));
        Assert.Equal(count, await db.AuditEvents.CountAsync(e => e.Type == "RefTestCreated", ct));
        Assert.Equal(sessions, await db.ExamSessions.CountAsync(ct));
        Assert.Equal(sessions, await db.ExamSessionEntries.CountAsync(ct));
        Assert.Equal(sessions, await db.ExamSessionSubmissions.CountAsync(ct));
        Assert.Equal(sessions, await db.AuditEvents.CountAsync(e => e.Type == "ExamSessionCreated", ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedBeforePreparationOrRevokedBeforeTheWrite(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database, inSession);
        var binding = await fixture.SourceAsync(ct);
        foreach (var invalid in new[]
        {
            binding with { Group = new(Guid.NewGuid(), binding.Group.Version) },
            binding with { Group = new(binding.Group.Id, binding.Group.Version + 1) },
            binding with { Member = new(binding.Member.Id, binding.Member.Version + 1) },
            binding with { Member = new(Guid.NewGuid(), binding.Member.Version) }
        })
        {
            var failure = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.SubmitAsync(invalid, ct));
            Assert.Equal(GroupRosterException.Stale, failure.Code);
        }
        Assert.Equal(0, fixture.Prepared);
        var before = new BeforeTransaction(_ => Task.CompletedTask);
        var refusal = await Assert.ThrowsAsync<GroupRosterException>(() =>
            fixture.SubmitAsync(binding, ct, before, revokeAt: 1));
        Assert.Equal(GroupRosterException.Unavailable, refusal.Code);
        Assert.Equal(1, fixture.Reauthorized);
        Assert.Equal(0, before.Calls);
        await AssertEffectsAsync(database, inSession, 0, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientFailureBeforeSavingRechecksLiveAccessBeforeOpeningAnotherTransaction(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database, inSession, retry: true);
        var binding = await fixture.SourceAsync(ct);
        var starts = 0;
        var before = new BeforeTransaction(_ =>
        {
            if (++starts == 1) throw new TimeoutException();
            return Task.CompletedTask;
        });
        var refusal = await Assert.ThrowsAsync<GroupRosterException>(() =>
            fixture.SubmitAsync(binding, ct, before, revokeAt: 2));
        Assert.Equal(GroupRosterException.Unavailable, refusal.Code);
        Assert.Equal(2, fixture.Reauthorized);
        Assert.Equal(1, starts);
        await AssertEffectsAsync(database, inSession, 0, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAfterFinalAuthorizationInvalidateEveryStagedWrite(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        foreach (var change in new[] { Removed, Renewed, Retired, Expired, Withdrawn })
        {
            var fixture = new Fixture(database, inSession);
            var binding = await fixture.SourceAsync(ct);
            var confirm = change == Withdrawn ? await fixture.RequestWithdrawalAsync(ct) : null;
            var before = new BeforeTransaction(async token =>
            {
                Assert.Equal(1, fixture.Reauthorized);
                if (confirm is not null)
                    await confirm(token);
                else if (change == Expired)
                    fixture.Clock.Now = fixture.Clock.Now.AddMonths(12);
                else
                {
                    fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
                    await fixture.Clock.Store().ChangeAsync(new(binding.Group, change,
                        Member: change == Retired ? null : binding.Member, StorageAuthorized: true), token);
                }
            });
            var refusal = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.SubmitAsync(binding, ct, before));
            Assert.Equal(GroupRosterException.Stale, refusal.Code);
            Assert.Equal(1, before.Calls);
            await AssertEffectsAsync(database, inSession, 0, ct);
        }
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAfterSavingIncludesAuditAndDoesNotReplayTheTrackedGraph(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database, inSession);
        var binding = await fixture.SourceAsync(ct);
        var fault = new AfterSave(() => throw new DbUpdateException("Rollback before commit."));
        var failure = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.SubmitAsync(binding, ct, fault));
        Assert.Equal(GroupRosterException.Unavailable, failure.Code);
        Assert.Equal(1, fault.Calls);
        await AssertEffectsAsync(database, inSession, 0, ct);

        var start = fixture.Clock.Now;
        var expiry = new AfterSave(() => fixture.Clock.Now = start.AddMonths(12));
        var stale = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.SubmitAsync(binding, ct, expiry));
        Assert.Equal(GroupRosterException.Stale, stale.Code);
        Assert.Equal(1, expiry.Calls);
        await AssertEffectsAsync(database, inSession, 0, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostAcknowledgementIsUnconfirmedUnlessAnIndependentReceiptProvesTheCommit(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database, inSession);
        var binding = await fixture.SourceAsync(ct);
        var loss = new LostAcknowledgement();
        if (inSession)
        {
            var winner = await fixture.SubmitAsync(binding, ct, loss);
            Assert.Equal(fixture.RequestId, Assert.IsType<ExamSessionSubmission>(winner).RequestId);
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.SubmitAsync(binding, ct, loss));
        Assert.Equal(1, loss.Calls);
        Assert.Equal(1, fixture.Reauthorized);
        await AssertEffectsAsync(database, inSession, 1, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingConfirmationThenRetirementRecoversOnlyTheCommittedSession(bool inSession)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database, inSession);
        var binding = await fixture.SourceAsync(ct);
        var before = new BeforeTransaction(async token =>
        {
            Assert.Null(await fixture.SubmitAsync(binding, token));
            await fixture.Clock.Store().ChangeAsync(new(binding.Group, Retired), token);
        });
        if (inSession)
        {
            var winner = await fixture.SubmitAsync(binding, ct, before);
            Assert.Equal(fixture.RequestId, Assert.IsType<ExamSessionSubmission>(winner).RequestId);
        }
        else
        {
            var stale = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.SubmitAsync(binding, ct, before));
            Assert.Equal(GroupRosterException.Stale, stale.Code);
        }
        Assert.Equal(1, before.Calls);
        Assert.Equal(2, fixture.Reauthorized);
        await AssertEffectsAsync(database, inSession, 1, ct);
    }
}
