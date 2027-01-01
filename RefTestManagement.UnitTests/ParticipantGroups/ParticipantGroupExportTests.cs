using System.Data;
using System.Data.Common;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;
using static Handball.Belgium.RefTestManagement.UnitTests.PersonalDataExportDeliveryTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupExportTests
{
    private static readonly ParticipantContact Contact =
        ParticipantContact.Create("Synthetic", "Fixture", "Stored@example.invalid");
    private static readonly ParticipantContact Different =
        ParticipantContact.Create("Distinct", "Person", Contact.Email);
    private static readonly ParticipantContact Elsewhere =
        ParticipantContact.Create("Unrelated", "Marker", "elsewhere@example.invalid");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture(TemplateDatabase database)
    {
        private readonly EphemeralDataProtectionProvider _provider = new();
        internal GroupStoreFixture Clock { get; } = new(database)
        {
            Now = new DateTime(2027, 1, 31, 12, 0, 0, DateTimeKind.Utc)
        };
        internal RecordingPdfService Pdf { get; } = new();
        internal RecordingEmailService Mail { get; } = new();

        internal IDbContextFactory<RefTestManagementContext> Factory(params IInterceptor[] interceptors) =>
            database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
                .. interceptors]);

        internal PersonalDataExportRequestService Service(RefTestManagementContext db) =>
            new(db, new JobEnqueueService(db, new RefTestInvitationTokenProtection(_provider),
                    NullLogger<JobEnqueueService>.Instance),
                new PersonalDataExportKeyProtection(_provider), new PrivacyChallengeConfiguration(),
                NullLogger<PersonalDataExportRequestService>.Instance);

        internal async Task<string> KeyAsync()
        {
            var protectedKey = await database.Db.PersonalDataExportRequests.AsNoTracking()
                .Select(r => r.ProtectedDeliveryKey).SingleAsync(Ct);
            return new PersonalDataExportKeyProtection(_provider).Unprotect(Assert.IsType<string>(protectedKey));
        }

        internal async Task<ParticipantGroup> SeedAsync()
        {
            var group = ParticipantGroup.Create("PrivateLabel", Clock.Now);
            group.Add(1, Contact, true, false, Clock.Now);
            database.Db.Add(group);
            await database.Db.SaveChangesAsync(Ct);
            database.Db.ChangeTracker.Clear();
            return group;
        }

        internal async Task<Guid> VerifyAsync()
        {
            await using var db = await Factory().CreateDbContextAsync(Ct);
            var service = Service(db);
            await service.RequestAsync($"  {Contact.MailboxKey} ", Ct);
            var key = await KeyAsync();
            Assert.True(await service.ConfirmAsync(key, Ct));
            Assert.False(await service.ConfirmAsync(key, Ct));
            return await db.PersonalDataExportRequests.Select(r => r.Id).SingleAsync(Ct);
        }

        internal async Task DeliverAsync(Guid requestId)
        {
            await using var db = await Factory().CreateDbContextAsync(Ct);
            var handler = new PersonalDataExportDeliveryEmailJobHandler(db, Pdf, Mail,
                new BackgroundJobConfiguration { MaxAttempts = 3 }, new RefTestExpirationConfiguration(),
                NullLogger<PersonalDataExportDeliveryEmailJobHandler>.Instance, Clock);
            await handler.HandleAsync(DeliveryJob(requestId), Ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedExportContainsOnlyMatchingContactsAndNeverUnreleasedResults(bool includeExam)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var now = fixture.Clock.Now;
        var active = ParticipantGroup.Create("PrivateLabelOne", now);
        var member = active.Add(1, Contact, true, false, now);
        active.Add(2, Elsewhere, true, false, now);
        var old = ParticipantGroup.Create("PrivateLabelTwo", now.AddMonths(-12));
        var expired = old.Add(1, Contact, true, false, old.CreatedAtUtc);
        var title = RefTestTitle.Create("Title");
        await using (var seed = await fixture.Factory().CreateDbContextAsync(Ct))
        {
            seed.AddRange(active, old, title);
            // An accent-insensitive collation must not deem a different mailbox a match.
            seed.Add(RefTest.Create(title.Id, "Other", "Entry", "Storéd@example.invalid",
                1, 15, ["q"], false, false, now: now));
            if (includeExam)
            {
                var start = now.AddDays(-1);
                var attempt = RefTest.Create(title.Id, Contact.FirstName, Contact.LastName, Contact.MailboxKey,
                    1, 15, ["q"], false, false, now: start,
                    schedule: new RefTestSchedule(InvitationMode.Disabled, null, start, now, "UTC"),
                    scoringPolicy: new ScoringPolicy(new(83, 1, -1, 0, false, false), ScoringOrigin.Deployment, start, 1));
                attempt.FreezePublication(new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.Manual),
                    false, PublicationOrigin.Override, start, 1));
                attempt.AcceptPrivacyNotice("fixture-v1", start);
                attempt.Start("fixture-v1", start);
                attempt.Complete(1, 1, 1, 100, ["answer-marker"], [], [], now: start.AddMinutes(2));
                seed.Add(attempt);
            }
            await seed.SaveChangesAsync(Ct);
        }

        var read = database.Db;
        var id = await fixture.VerifyAsync();
        var request = await read.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(Contact.Email, request.Email);
        Assert.NotNull(request.VerifiedAt);
        Assert.Null(request.KeyHash);
        Assert.Null(request.ProtectedDeliveryKey);
        var jobs = await read.Jobs.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(2, jobs.Count);
        Assert.Single(jobs, j => j.JobType == JobType.PersonalDataExportChallengeEmail);
        Assert.Single(jobs, j => j.JobType == JobType.PersonalDataExportDeliveryEmail);
        foreach (var job in jobs)
        {
            using var payload = JsonDocument.Parse(job.Payload);
            var property = Assert.Single(payload.RootElement.EnumerateObject());
            Assert.Equal("requestId", property.Name);
            Assert.Equal(id, property.Value.GetGuid());
        }

        await fixture.DeliverAsync(id);
        await fixture.DeliverAsync(id);
        Assert.Equal(Contact.Email, Assert.Single(fixture.Mail.Recipients));
        var document = Assert.IsType<PersonalDataExportDocumentData>(fixture.Pdf.Document);
        Assert.Equal(Contact.Email, document.RecipientEmail);
        Assert.Equal([1, 2], document.Memberships.Select(m => m.GroupNumber));
        foreach (var expected in new[] { member, expired })
        {
            var row = Assert.Single(document.Memberships, m => m.Expired == (expected == expired));
            Assert.Equal(Contact.FirstName, row.FirstName);
            Assert.Equal(Contact.LastName, row.LastName);
            Assert.Equal(Contact.Email, row.Email);
            Assert.Equal(expected.ConfirmedAtUtc, row.ConfirmedAtUtc);
            Assert.Equal(expected.ExpiresAtUtc, row.ExpiresAtUtc);
        }

        var rendered = JsonSerializer.Serialize(document);
        foreach (var marker in new[] { "PrivateLabel", Elsewhere.Email, "answer-marker", member.Id.ToString(),
                     expired.Id.ToString(), active.Id.ToString(), old.Id.ToString(), "ParticipantGroup" })
            Assert.DoesNotContain(marker, rendered, StringComparison.OrdinalIgnoreCase);
        var events = await read.AuditEvents.Where(e => e.StreamId == id.ToString()).ToListAsync(Ct);
        Assert.Equal(includeExam, events.Any(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent));
        Assert.Single(events, e => e.Type == PersonalDataExportDeliveredEvent.EventType);
        Assert.DoesNotContain(Contact.Email, JsonSerializer.Serialize(events), StringComparison.OrdinalIgnoreCase);
        if (!includeExam)
        {
            Assert.Empty(document.RefTests);
            Assert.Empty(document.AuditEvents);
            return;
        }

        var result = Assert.Single(document.RefTests);
        Assert.Equal(PublicationContent.None, result.Published);
        Assert.True(result.RequiresPrivacyFollowUp);
        Assert.Null(result.Percentage);
        Assert.Null(result.QuestionScore);
        Assert.Null(result.AnswerScore);
        Assert.Null(result.AnswerTotal);
        var saved = await read.RefTests.AsNoTracking().SingleAsync(t => t.Id == result.Id, Ct);
        Assert.Equal("fixture-v1", saved.PrivacyNoticeVersion);
        Assert.Equal(now.AddDays(-1), saved.PrivacyNoticeAcceptedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedContactsRequireStaffVerificationAtIssuanceAndConfirmation(bool alreadyShared)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        await using var db = await fixture.Factory().CreateDbContextAsync(Ct);
        var service = fixture.Service(db);
        await service.RequestAsync("unmatched@example.invalid", Ct);
        Assert.False(await db.Jobs.AnyAsync(Ct));
        string? key = null;
        if (!alreadyShared)
        {
            await service.RequestAsync(Contact.Email, Ct);
            key = await fixture.KeyAsync();
        }

        await fixture.Clock.Store().ChangeAsync(new(new(group.Id, group.Version), Added,
            Contact: Different, StorageAuthorized: true, ConfirmDistinct: true), Ct);
        if (alreadyShared)
        {
            await service.RequestAsync(Contact.Email, Ct);
            Assert.False(await db.PersonalDataExportRequests.AnyAsync(Ct));
            Assert.False(await db.Jobs.AnyAsync(Ct));
        }
        else
        {
            Assert.False(await service.ConfirmAsync(key, Ct));
            var request = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
            Assert.Empty(request.Email);
            Assert.Null(request.KeyHash);
            Assert.Null(request.ProtectedDeliveryKey);
            Assert.Null(request.VerifiedAt);
            Assert.Null(request.MailboxReviewRequirementId);
            Assert.False(await db.Jobs.AnyAsync(j => j.JobType == JobType.PersonalDataExportDeliveryEmail, Ct));
        }
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguityAppearingAfterVerificationStopsDeliveryAndFlagsOnePrivateFollowUp(bool afterRender)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        var id = await fixture.VerifyAsync();
        Task AddSecondPersonAsync(CancellationToken ct) =>
            fixture.Clock.Store().ChangeAsync(new(new(group.Id, group.Version), Added,
                Contact: Different, StorageAuthorized: true, ConfirmDistinct: true), ct);

        if (afterRender) fixture.Mail.PrepareEmailAsync = AddSecondPersonAsync;
        else await AddSecondPersonAsync(Ct);
        await fixture.DeliverAsync(id);
        Assert.Equal(afterRender, fixture.Pdf.Document is not null);
        Assert.Equal(afterRender ? 1 : 0, fixture.Mail.FinalDeliverabilityCheckCount);
        Assert.Empty(fixture.Mail.Recipients);
        var read = database.Db;
        var request = await read.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Empty(request.Email);
        var review = await read.MailboxReviewRequirements.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(review.Id, request.MailboxReviewRequirementId);
        Assert.NotNull(request.HeldAtUtc);
        var flag = await read.AuditEvents.SingleAsync(e => e.StreamId == id.ToString() &&
            e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct);
        Assert.Equal("System", flag.ActorName);
        Assert.Empty(flag.ActorEmail);
        Assert.Equal("""{"followUpRequired":true}""", flag.Data);
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == PersonalDataExportDeliveredEvent.EventType, Ct));
        Assert.Equal(2, await read.ParticipantGroupMembers.CountAsync(Ct));
        var current = await read.ParticipantGroups.AsNoTracking().Include(g => g.Members).SingleAsync(Ct);
        var second = Assert.Single(current.Members, m => m.Contact == Different);
        await fixture.Clock.Store().ChangeAsync(new(new(current.Id, current.Version), Removed,
            Member: new(second.Id, second.Version)), Ct);
        fixture.Mail.PrepareEmailAsync = null;
        await fixture.DeliverAsync(id);
        Assert.Empty(fixture.Mail.Recipients);
        Assert.Equal(1, await read.ParticipantGroupMembers.CountAsync(Ct));
        Assert.Equal(review.Id, await read.PersonalDataExportRequests.Select(r => r.MailboxReviewRequirementId).SingleAsync(Ct));
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct));
    }

    [Theory]
    [InlineData(Renamed)]
    [InlineData(Renewed)]
    [InlineData(Expired)]
    public async Task ChangedRevisionOrExpiryBoundaryRequiresANewDocument(ParticipantGroupChange change)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        var member = Assert.Single(group.Members);
        var id = await fixture.VerifyAsync();
        fixture.Mail.PrepareEmailAsync = async ct =>
        {
            if (change == Expired)
            {
                // The cleanup worker has not run. The retained row must still show that it has expired.
                fixture.Clock.Now = member.ExpiresAtUtc;
                return;
            }
            fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
            var revision = new GroupRevision(group.Id, group.Version);
            await fixture.Clock.Store().ChangeAsync(change == Renamed
                ? new(revision, Renamed, "ChangedLabel")
                : new(revision, Renewed, Member: new(member.Id, member.Version), StorageAuthorized: true), ct);
        };

        await Assert.ThrowsAsync<PersonalDataExportDeliveryException>(() => fixture.DeliverAsync(id));
        Assert.Empty(fixture.Mail.Recipients);
        var before = Assert.Single(fixture.Pdf.Document!.Memberships);
        Assert.False(before.Expired);
        fixture.Mail.PrepareEmailAsync = null;
        await fixture.DeliverAsync(id);
        Assert.Single(fixture.Mail.Recipients);
        Assert.Equal(2, fixture.Mail.FinalDeliverabilityCheckCount);
        var after = Assert.Single(fixture.Pdf.Document!.Memberships);
        Assert.Equal(change == Expired, after.Expired);
        Assert.Equal(change == Renewed ? fixture.Clock.Now : before.ConfirmedAtUtc, after.ConfirmedAtUtc);
        Assert.DoesNotContain("ChangedLabel", JsonSerializer.Serialize(fixture.Pdf.Document));
    }

    [Theory]
    [InlineData(Corrected, false)]
    [InlineData(Corrected, true)]
    [InlineData(Removed, false)]
    [InlineData(Expired, false)]
    [InlineData(Retired, false)]
    public async Task RemovalOrCorrectionDuringPreparationRevokesTheSnapshotAndAnyRetry(
        ParticipantGroupChange change, bool keepAddress)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        var id = await fixture.VerifyAsync();
        fixture.Mail.PrepareEmailAsync = ct =>
            ChangeOrPurgeAsync(fixture, group, change, keepAddress ? Different : Elsewhere, ct);
        await fixture.DeliverAsync(id);
        Assert.Single(fixture.Pdf.Document!.Memberships);
        Assert.Empty(fixture.Mail.Recipients);
        Assert.Equal(1, fixture.Mail.FinalDeliverabilityCheckCount);
        var request = await database.Db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Empty(request.Email);
        Assert.False(await database.Db.Jobs.AnyAsync(j => j.Status != JobStatus.Cancelled, Ct));
        fixture.Mail.PrepareEmailAsync = null;
        await fixture.DeliverAsync(id);
        Assert.Equal(1, fixture.Mail.FinalDeliverabilityCheckCount);
        Assert.Empty(fixture.Mail.Recipients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErasureBeforeAndAfterProviderAcceptanceNeverRestoresAnAddressOrResends(bool accepted)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        var id = await fixture.VerifyAsync();
        if (accepted) await fixture.DeliverAsync(id);
        await ChangeOrPurgeAsync(fixture, group, Removed, Elsewhere, Ct);
        await fixture.DeliverAsync(id);
        Assert.Equal(accepted ? 1 : 0, fixture.Mail.Recipients.Count);
        Assert.Equal(accepted, fixture.Pdf.Document is not null);
        Assert.Equal(accepted, await database.Db.AuditEvents.AnyAsync(e =>
            e.StreamId == id.ToString() && e.Type == PersonalDataExportDeliveredEvent.EventType, Ct));
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(Ct));
        Assert.Empty((await database.Db.PersonalDataExportRequests.SingleAsync(Ct)).Email);
    }

    private static async Task ChangeOrPurgeAsync(Fixture fixture, ParticipantGroup group,
        ParticipantGroupChange change, ParticipantContact replacement, CancellationToken ct,
        params IInterceptor[] interceptors)
    {
        var member = Assert.Single(group.Members);
        if (change == Expired)
        {
            fixture.Clock.Now = member.ExpiresAtUtc;
            var cleaner = new ParticipantGroupPrivacyService(fixture.Factory(interceptors), fixture.Clock);
            Assert.Equal((1, 0), await cleaner.ExpireAsync(ct));
            return;
        }

        await fixture.Clock.Store(interceptors).ChangeAsync(new(new(group.Id, group.Version), change,
            Member: change == Retired ? null : new(member.Id, member.Version),
            Contact: change == Corrected ? replacement : null, StorageAuthorized: change == Corrected), ct);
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
    public async Task NeitherCommitOrderLeavesAChallengeForTheFormerMailbox(
        ParticipantGroupChange change, bool issueFirst)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var fixture = new Fixture(database);
        var group = await fixture.SeedAsync();
        string? key = null;

        async Task IssueAsync(params IInterceptor[] interceptors)
        {
            await using var db = await fixture.Factory(interceptors).CreateDbContextAsync(Ct);
            await fixture.Service(db).RequestAsync(Contact.Email, Ct);
            if (issueFirst) key = await fixture.KeyAsync();
        }

        var barrier = new BeforeTransaction(() => issueFirst
            ? IssueAsync()
            : ChangeOrPurgeAsync(fixture, group, change, Elsewhere, Ct));
        if (issueFirst) await ChangeOrPurgeAsync(fixture, group, change, Elsewhere, Ct, barrier);
        else await IssueAsync(barrier);
        Assert.True(barrier.Completed);

        var read = database.Db;
        Assert.False(await read.ParticipantGroupMembers.AnyAsync(m => m.Email == Contact.Email, Ct));
        if (!issueFirst)
        {
            Assert.False(await read.PersonalDataExportRequests.AnyAsync(Ct));
            Assert.False(await read.Jobs.AnyAsync(Ct));
            return;
        }

        var stale = await read.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Empty(stale.Email);
        Assert.Null(stale.ProtectedDeliveryKey);
        Assert.Null(stale.KeyHash);
        Assert.Equal(JobStatus.Cancelled, (await read.Jobs.SingleAsync(Ct)).Status);
        await using var verify = await fixture.Factory().CreateDbContextAsync(Ct);
        Assert.False(await fixture.Service(verify).ConfirmAsync(key, Ct));
    }

    // Exercise both commit orders with independent connections, before the second serializable lock.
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
}
