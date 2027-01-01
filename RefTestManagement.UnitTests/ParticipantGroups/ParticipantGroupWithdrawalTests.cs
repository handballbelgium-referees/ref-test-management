using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupWithdrawalTests
{
    private static readonly ParticipantContact Contact =
        ParticipantContact.Create("Synthetic", "Marker", "marker@example.invalid");
    private static readonly ParticipantContact Other =
        ParticipantContact.Create("Other", "Entry", "elsewhere@example.invalid");
    private static readonly DateTime Now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Fixture(TemplateDatabase database)
    {
        private readonly EphemeralDataProtectionProvider _provider = new();
        internal GroupStoreFixture Clock { get; } = new(database) { Now = Now };
        internal HttpContextAccessor Accessor { get; } = new();

        internal IDbContextFactory<RefTestManagementContext> Factory(params IInterceptor[] interceptors) =>
            database.Factory([new AuditSaveChangesInterceptor(Accessor, new AuditLogOptions()), .. interceptors]);

        internal PrivacyWithdrawalRequestService Service(RefTestManagementContext db) =>
            new(db, new JobEnqueueService(db, new RefTestInvitationTokenProtection(_provider),
                    NullLogger<JobEnqueueService>.Instance),
                new PersonalDataExportKeyProtection(_provider), new RefTestSessionTokenService(_provider, Clock),
                new PrivacyChallengeConfiguration(), new BackgroundJobConfiguration(),
                NullLogger<PrivacyWithdrawalRequestService>.Instance, Clock);

        internal async Task<string> PendingKeyAsync(CancellationToken ct)
        {
            var protectedKey = await database.Db.PrivacyWithdrawalChallenges.AsNoTracking()
                .Where(c => c.KeyHash != null).Select(c => c.ProtectedDeliveryKey).SingleAsync(ct);
            return new PersonalDataExportKeyProtection(_provider).Unprotect(Assert.IsType<string>(protectedKey));
        }
    }

    [Fact]
    public void MembershipCountsAreIndependentAndMustNotBeNegativeOrAllZero()
    {
        var hash = PrivacyWithdrawalChallenge.HashNormalizedEmail(Contact.MailboxKey);
        var key = TokenService.GenerateBase64Url(32);
        PrivacyWithdrawalChallenge Create(int count) => PrivacyWithdrawalChallenge.Create(
            Contact.Email, hash, key, "protected", Now, Now.AddHours(1), 0, matchingMembershipCount: count);
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(0));
        var challenge = Create(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => challenge.Renew(Contact.Email, hash, key, "protected",
            Now.AddHours(1), Now.AddHours(2), 1, matchingMembershipCount: -1));
        // A pre-upgrade challenge event has no membership count and still represents zero memberships.
        var legacy = PrivacyWithdrawalChallenge.Create(Contact.Email, hash, key, "protected", Now, Now.AddHours(1), 1);
        var data = JsonSerializer.SerializeToElement(Assert.Single(legacy.DomainEvents).GetChanges());
        Assert.Equal(0, data.GetProperty("matchingMembershipCount").GetInt32());
    }

    [Fact]
    public async Task VerifiedGroupOnlyMailboxPurgesMatchingAndUnsweptCopiesAcrossPagesWithoutABatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        await using var db = await fixture.Factory().CreateDbContextAsync(ct);
        var groups = Enumerable.Range(1, 101).Select(i =>
        {
            var created = i == 1 ? Now.AddMonths(-12) : Now;
            var group = ParticipantGroup.Create($"Group {i}", created);
            group.Add(1, Contact, true, false, created);
            return group;
        }).ToArray();
        var remaining = groups[1].Add(2, Other, true, false, Now);
        db.ParticipantGroups.AddRange(groups);
        await db.SaveChangesAsync(ct);

        var service = fixture.Service(db);
        await service.RequestAsync("unmatched@example.invalid", ct);
        Assert.False(await db.Jobs.AnyAsync(ct));
        await service.RequestAsync($"  {Contact.MailboxKey}  ", ct);
        await service.RequestAsync(Contact.Email, ct);
        var key = await fixture.PendingKeyAsync(ct);
        var issued = await db.AuditEvents.SingleAsync(e => e.Type == "PrivacyWithdrawalChallengeCreated", ct);
        using var counts = JsonDocument.Parse(issued.Data!);
        Assert.Equal(101, counts.RootElement.GetProperty("matchingMembershipCount").GetInt32());
        Assert.Equal(0, counts.RootElement.GetProperty("matchingRetryCount").GetInt32());
        Assert.Equal(0, counts.RootElement.GetProperty("matchingRefTestCount").GetInt32());
        var job = await db.Jobs.SingleAsync(ct);
        Assert.Equal(JobType.PrivacyWithdrawalChallengeEmail, job.JobType);
        using var payload = JsonDocument.Parse(job.Payload);
        Assert.Equal("challengeId", Assert.Single(payload.RootElement.EnumerateObject()).Name);

        try
        {
            fixture.Accessor.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "staff")], "test"))
            };
            Assert.True(await service.ConfirmAsync(key, ct));
        }
        finally
        {
            fixture.Accessor.HttpContext = null;
        }
        Assert.False(await service.ConfirmAsync(key, ct));
        var read = database.Db;
        Assert.Equal(remaining.Id, (await read.ParticipantGroupMembers.SingleAsync(ct)).Id);
        Assert.False(await read.PrivacyWithdrawalBatches.AnyAsync(ct));
        Assert.False(await read.PrivacyWithdrawalBatchTargets.AnyAsync(ct));
        Assert.Single(await read.Jobs.ToArrayAsync(ct));
        var consumed = await read.PrivacyWithdrawalChallenges.SingleAsync(ct);
        Assert.NotNull(consumed.VerifiedAt);
        Assert.Empty(consumed.Email);
        Assert.Null(consumed.ProtectedDeliveryKey);
        var events = await read.AuditEvents.Where(e => e.Type == "ParticipantGroupWithdrawn").ToArrayAsync(ct);
        Assert.Equal(groups.Select(g => g.Id.ToString()).Order(), events.Select(e => e.StreamId).Order());
        var revisions = await read.ParticipantGroups.ToDictionaryAsync(g => g.Id, g => g.Version, ct);
        foreach (var group in groups)
        {
            Assert.Equal(group.Version + 1, revisions[group.Id]);
            var audit = Assert.Single(events, e => e.StreamId == group.Id.ToString());
            Assert.Equal("Verified participant", audit.ActorName);
            Assert.Empty(audit.ActorEmail);
            using var data = JsonDocument.Parse(audit.Data!);
            Assert.Equal(1, data.RootElement.GetProperty("count").GetInt32());
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public async Task AmbiguousMailboxRequiresStaffReviewBeforeAnyChallenge(int groupCount, bool invalidLegacyName)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        if (groupCount > 0)
        {
            var first = ParticipantGroup.Create("First", Now);
            first.Add(1, Contact, true, false, Now);
            database.Db.Add(first);
        }
        if (groupCount == 2)
        {
            var second = ParticipantGroup.Create("Second", Now);
            second.Add(1, ParticipantContact.Create("Distinct", "Person", Contact.MailboxKey), true, false, Now);
            database.Db.Add(second);
        }
        else
        {
            var title = RefTestTitle.Create("Title");
            var name = invalidLegacyName ? "Legacy\tEntry" : "Distinct";
            database.Db.AddRange(title, RefTest.Create(title.Id, name, "Person", Contact.MailboxKey,
                1, 15, ["q"], false, false, now: Now));
            if (groupCount == 0)
                database.Db.Add(RefTest.Create(title.Id, Contact.FirstName, Contact.LastName, Contact.Email,
                    1, 15, ["q"], false, false, now: Now));
        }
        await database.Db.SaveChangesAsync(ct);
        await using var db = await fixture.Factory().CreateDbContextAsync(ct);
        await fixture.Service(db).RequestAsync(Contact.Email, ct);
        Assert.False(await db.PrivacyWithdrawalChallenges.AnyAsync(ct));
        Assert.False(await db.Jobs.AnyAsync(ct));
        Assert.Equal(groupCount, await db.ParticipantGroupMembers.CountAsync(ct));
        Assert.Equal(2 - groupCount, await db.RefTests.CountAsync(ct));
        var review = await db.MailboxReviewRequirements.SingleAsync(ct);
        Assert.Equal(MailboxReviewReason.ConflictingRecords, review.Reason);
        var discovery = await db.AuditEvents.SingleAsync(ct);
        Assert.Equal("MailboxReviewRaised", discovery.Type);
        Assert.Equal(review.Id.ToString(), discovery.StreamId);
        Assert.Null(discovery.Data);
    }

    [Theory]
    [InlineData(Removed, false)]
    [InlineData(Corrected, false)]
    [InlineData(Removed, true)]
    public async Task PendingChallengeCannotTransferToAnotherPersonAtTheSameAddress(
        ParticipantGroupChange change, bool originalRetainedElsewhere)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        var store = fixture.Clock.Store();
        var group = await store.CreateAsync("First", ct);
        group = await store.ChangeAsync(new(new(group.Id, group.Version), Added,
            Contact: Contact, StorageAuthorized: true), ct);
        var original = Assert.Single(group.Members);
        await using var db = await fixture.Factory().CreateDbContextAsync(ct);
        var service = fixture.Service(db);
        await service.RequestAsync(Contact.Email, ct);
        var key = await fixture.PendingKeyAsync(ct);

        var replacement = ParticipantContact.Create("Distinct", "Person", Contact.Email);
        if (originalRetainedElsewhere)
        {
            var second = await store.CreateAsync("Second", ct);
            await store.ChangeAsync(new(new(second.Id, second.Version), Added,
                Contact: Contact, StorageAuthorized: true), ct);
        }
        else if (change == Removed)
        {
            group = await store.ChangeAsync(new(new(group.Id, group.Version), Added,
                Contact: replacement, StorageAuthorized: true, ConfirmDistinct: true), ct);
        }

        await store.ChangeAsync(new(new(group.Id, group.Version), change,
            Member: new(original.Id, original.Version), Contact: change == Corrected ? replacement : null,
            StorageAuthorized: change == Corrected), ct);
        var read = database.Db;
        var challenge = await read.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct);
        var job = await read.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobType.PrivacyWithdrawalChallengeEmail, job.JobType);
        if (originalRetainedElsewhere)
        {
            Assert.True(challenge.IsPendingAt(fixture.Clock.Now));
            Assert.Equal(JobStatus.Pending, job.Status);
            Assert.True(await service.ConfirmAsync(key, ct));
            Assert.False(await read.ParticipantGroupMembers.AnyAsync(ct));
            return;
        }

        Assert.Empty(challenge.Email);
        Assert.Null(challenge.KeyHash);
        Assert.Null(challenge.ProtectedDeliveryKey);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.False(await service.ConfirmAsync(key, ct));
        var retained = await read.ParticipantGroupMembers.AsNoTracking().SingleAsync(ct);
        Assert.True(retained.Contact == replacement);
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "ParticipantGroupWithdrawn", ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedConfirmationRechecksAmbiguityBeforeErasingAnyPopulation(bool newlyShared)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        var group = ParticipantGroup.Create("Group", Now);
        group.Add(1, Contact, true, false, Now);
        var title = RefTestTitle.Create("Title");
        var exam = RefTest.Create(title.Id, Contact.FirstName, Contact.LastName, Contact.Email,
            1, 15, ["q"], false, false, now: Now);
        var session = ExamSession.Create(Guid.NewGuid(), "Session", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), Now);
        var retry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now);
        retry.RecordFailure(ExamEntryFailure.Invitation, "retry-marker", TokenService.HashBytes(Contact.MailboxKey), Now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [retry], Now);
        database.Db.AddRange(title, exam, session, retry, receipt, group);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        await using var db = await fixture.Factory().CreateDbContextAsync(ct);
        var service = fixture.Service(db);
        await service.RequestAsync(Contact.Email, ct);
        var key = await fixture.PendingKeyAsync(ct);
        var issued = await db.AuditEvents.SingleAsync(e => e.Type == "PrivacyWithdrawalChallengeCreated", ct);
        using var counts = JsonDocument.Parse(issued.Data!);
        foreach (var name in new[] { "matchingMembershipCount", "matchingRetryCount", "matchingRefTestCount" })
            Assert.Equal(1, counts.RootElement.GetProperty(name).GetInt32());

        if (newlyShared)
        {
            var shared = ParticipantContact.Create("Distinct", "Person", Contact.MailboxKey);
            var saved = await fixture.Clock.Store().ChangeAsync(new(new(group.Id, 2), Added, Contact: shared,
                StorageAuthorized: true, ConfirmDistinct: true), ct);
            Assert.False(await service.ConfirmAsync(key, ct));
            Assert.Equal(2, await database.Db.ParticipantGroupMembers.CountAsync(ct));
            Assert.NotNull((await database.Db.ExamSessionEntries.AsNoTracking().SingleAsync(ct)).ProtectedMatch);
            Assert.False(await database.Db.PrivacyWithdrawalBatches.AnyAsync(ct));
            Assert.False(await database.Db.PrivacyWithdrawalBatchTargets.AnyAsync(ct));
            Assert.False(await database.Db.Jobs.AnyAsync(j => j.JobType == JobType.PrivacyWithdrawalBatch, ct));
            var challenge = await database.Db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct);
            Assert.Null(challenge.KeyHash);
            Assert.Null(challenge.ProtectedDeliveryKey);
            Assert.Empty(challenge.Email);
            Assert.Null(challenge.VerifiedAt);
            var review = await database.Db.MailboxReviewRequirements.AsNoTracking().SingleAsync(ct);
            Assert.Equal(MailboxReviewReason.ConfirmedSharing, review.Reason);
            var second = Assert.Single(saved.Members, m => m.FirstName == shared.FirstName);
            await fixture.Clock.Store().ChangeAsync(new(new(group.Id, 3), Removed,
                Member: new(second.Id, second.Version)), ct);
            Assert.False(await service.ConfirmAsync(key, ct));
            await service.RequestAsync(Contact.Email, ct);
            Assert.Equal(review.Id, await database.Db.MailboxReviewRequirements.Select(r => r.Id).SingleAsync(ct));
            Assert.False(await database.Db.PrivacyWithdrawalChallenges.AnyAsync(c => c.KeyHash != null, ct));
            Assert.False(await database.Db.Jobs.AnyAsync(j => j.Status == JobStatus.Pending, ct));
            Assert.True(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
            return;
        }

        Assert.True(await service.ConfirmAsync(key, ct));
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        var entry = await database.Db.ExamSessionEntries.SingleAsync(ct);
        Assert.Equal(ExamEntryDisposition.Withdrawn, entry.Disposition);
        Assert.Null(entry.ProtectedMatch);
        Assert.Null(entry.EmailLookupKey);
        var target = await database.Db.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
        Assert.Equal(exam.Id, target.RefTestId);
        Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, target.Authority);
        var batch = await database.Db.PrivacyWithdrawalBatches.SingleAsync(ct);
        var job = await database.Db.Jobs.SingleAsync(j => j.JobType == JobType.PrivacyWithdrawalBatch, ct);
        using var payload = JsonDocument.Parse(job.Payload);
        Assert.Equal("batchId", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        Assert.Equal(batch.Id, payload.RootElement.GetProperty("batchId").GetGuid());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvitationTokenNeverAuthorizesMailboxErasure(bool pendingMailboxRequest)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        var group = ParticipantGroup.Create("Group", Now);
        var member = group.Add(1, Contact, true, false, Now);
        var title = RefTestTitle.Create("Title");
        var exam = RefTest.Create(title.Id, Contact.FirstName, Contact.LastName, Contact.Email,
            1, 15, ["q"], false, false, now: Now);
        var token = exam.GetIssuedToken();
        database.Db.AddRange(title, exam, group);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        await using var db = await fixture.Factory().CreateDbContextAsync(ct);
        var service = fixture.Service(db);
        if (pendingMailboxRequest) await service.RequestAsync(Contact.Email, ct);
        Assert.True(await service.RequestForParticipantAsync(token, ct));
        var target = await database.Db.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
        Assert.Equal(exam.Id, target.RefTestId);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, target.Authority);
        Assert.Equal(member.Id, (await database.Db.ParticipantGroupMembers.SingleAsync(ct)).Id);
        var attempt = await db.RefTests.SingleAsync(ct);
        await new RefTestPrivacyErasureService(db, fixture.Clock)
            .EraseAsync(attempt, ErasureInitiator.Participant, ct);
        Assert.Equal(member.Id, (await database.Db.ParticipantGroupMembers.SingleAsync(ct)).Id);
        if (pendingMailboxRequest)
            Assert.True((await database.Db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct))
                .IsPendingAt(fixture.Clock.Now));
        else
            Assert.False(await database.Db.PrivacyWithdrawalChallenges.AnyAsync(ct));
    }

    [Theory]
    [InlineData(Removed, true)]
    [InlineData(Removed, false)]
    [InlineData(Corrected, true)]
    [InlineData(Corrected, false)]
    [InlineData(Retired, true)]
    [InlineData(Retired, false)]
    [InlineData(Expired, true)]
    [InlineData(Expired, false)]
    public async Task EitherCommitOrderPreventsDeliveryToTheFormerMailbox(ParticipantGroupChange change, bool issueFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new Fixture(database);
        var group = ParticipantGroup.Create("Group", Now);
        var member = group.Add(1, Contact, true, false, Now);
        database.Db.Add(group);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        if (change == Expired) fixture.Clock.Now = member.ExpiresAtUtc;
        string? key = null;

        async Task IssueAsync(params IInterceptor[] interceptors)
        {
            await using var db = await fixture.Factory(interceptors).CreateDbContextAsync(ct);
            await fixture.Service(db).RequestAsync(Contact.Email, ct);
            if (issueFirst) key = await fixture.PendingKeyAsync(ct);
        }

        async Task RemoveAsync(params IInterceptor[] interceptors)
        {
            if (change == Expired)
            {
                var cleaner = new ParticipantGroupPrivacyService(fixture.Factory(interceptors), fixture.Clock);
                Assert.Equal((1, 0), await cleaner.ExpireAsync(ct));
                return;
            }
            await fixture.Clock.Store(interceptors).ChangeAsync(new ParticipantGroupCommand(
                new(group.Id, group.Version), change,
                Member: change == Retired ? null : new(member.Id, member.Version),
                Contact: change == Corrected ? Other : null, StorageAuthorized: change == Corrected), ct);
        }

        var barrier = new BeforeTransaction(() => issueFirst ? IssueAsync() : RemoveAsync());
        if (issueFirst) await RemoveAsync(barrier);
        else await IssueAsync(barrier);
        Assert.True(barrier.Completed);
        var read = database.Db;
        Assert.False(await read.ParticipantGroupMembers.AnyAsync(m => m.Email == Contact.Email, ct));
        if (issueFirst)
        {
            var stale = await read.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct);
            Assert.Empty(stale.Email);
            Assert.Null(stale.ProtectedDeliveryKey);
            Assert.Null(stale.KeyHash);
            Assert.Equal(JobStatus.Cancelled, (await read.Jobs.SingleAsync(ct)).Status);
            await using var verify = await fixture.Factory().CreateDbContextAsync(ct);
            Assert.False(await fixture.Service(verify).ConfirmAsync(key, ct));
        }
        else
        {
            Assert.False(await read.PrivacyWithdrawalChallenges.AnyAsync(ct));
            Assert.False(await read.Jobs.AnyAsync(ct));
        }
    }

    // Let a competing operation finish before the second context acquires its serializable lock.
    // Use independent connections even on SQLite, without relying on delays or scheduler timing.
    private sealed class BeforeTransaction(Func<Task> competingWrite) : DbTransactionInterceptor
    {
        internal bool Completed { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(IsolationLevel.Serializable, eventData.IsolationLevel);
            await competingWrite();
            Completed = true;
            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredKeyCannotReplayAndFailedAttributionRollsBackBeforeAnyRetry(bool transient)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new Fixture(database);
        var group = ParticipantGroup.Create("Group", Now);
        var member = group.Add(1, Contact, true, false, Now);
        database.Db.Add(group);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        var fault = new AttributionFailure(transient);
        await using var db = await fixture.Factory(fault).CreateDbContextAsync(ct);
        var service = fixture.Service(db);
        await service.RequestAsync(Contact.Email, ct);
        var expired = await fixture.PendingKeyAsync(ct);
        fixture.Clock.Now = Now.AddDays(1);
        await service.RequestAsync(Contact.Email, ct);
        var current = await fixture.PendingKeyAsync(ct);
        Assert.False(await service.ConfirmAsync(expired, ct));
        Assert.Equal(transient, await service.ConfirmAsync(current, ct));
        Assert.True(fault.Triggered);
        if (!transient)
        {
            var retained = await database.Db.ParticipantGroupMembers.AsNoTracking().SingleAsync(ct);
            Assert.Equal(member.Id, retained.Id);
            Assert.Equal(2, (await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(ct)).Version);
            Assert.Null((await database.Db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct)).VerifiedAt);
            Assert.False(await database.Db.AuditEvents.AnyAsync(e => e.Type == "ParticipantGroupWithdrawn", ct));
            Assert.True(await service.ConfirmAsync(current, ct));
        }
        Assert.False(await service.ConfirmAsync(current, ct));
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        Assert.Single(await database.Db.AuditEvents.Where(e => e.Type == "ParticipantGroupWithdrawn").ToArrayAsync(ct));
    }

    private sealed class AttributionFailure(bool transient) : SaveChangesInterceptor
    {
        internal bool Triggered { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Triggered && eventData.Context!.ChangeTracker.Entries<AuditEvent>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Type == "ParticipantGroupWithdrawn"))
            {
                Triggered = true;
                if (transient) throw new DbUpdateConcurrencyException();
                throw new InvalidOperationException("Simulated attribution failure.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
