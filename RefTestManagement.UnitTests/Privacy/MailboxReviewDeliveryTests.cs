using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.PersonalDataExportDeliveryTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewDeliveryTests
{
    private const string Address = "delivery@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly RecordingEmailService _mail = new();
    private readonly CountingPdf _pdf = new();

    private sealed class CountingPdf : IPersonalDataExportPdfService
    {
        internal int Calls { get; private set; }
        internal Func<Task>? DuringRender { get; set; }

        public async Task<IReadOnlyList<EmailAttachment>> GenerateAttachmentsAsync(PersonalDataExportDocumentData document)
        {
            Calls++;
            Assert.Single(document.Memberships);
            if (DuringRender is not null) await DuringRender();
            return [new EmailAttachment("fixture.pdf", [(byte)Calls])];
        }
    }

    private static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database) =>
        database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));

    private async Task<(Guid RequestId, Guid JobId)> SeedAsync(TemplateDatabase database, bool abandoned = false)
    {
        var db = database.Db;
        var group = ParticipantGroup.Create("Fixture", _now.AddDays(-1));
        group.Add(1, ParticipantContact.Create("Synthetic", "Entry", Address), true, false, _now.AddDays(-1));
        var request = CreateVerifiedRequest(Address);
        var job = DeliveryJob(request.Id);
        if (abandoned)
        {
            var claim = _now.AddHours(-1);
            job.MarkAsProcessing(TimeSpan.FromMinutes(5), claim);
            Assert.True(request.TryStartPersonalDataExportDelivery(claim, TimeSpan.FromMinutes(5), false));
        }
        db.AddRange(group, request, job);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        return (request.Id, job.Id);
    }

    private async Task<Guid> QueueAsync(TemplateDatabase database, Guid? previous = null)
    {
        await using var db = await database.Factory().CreateDbContextAsync(Ct);
        if (!previous.HasValue)
        {
            var fresh = CreateVerifiedRequest(Address);
            db.Add(fresh);
            previous = fresh.Id;
        }
        var queued = DeliveryJob(previous.Value);
        db.Add(queued);
        await db.SaveChangesAsync(Ct);
        return queued.Id;
    }

    private async Task DeliverAsync(TemplateDatabase database, Guid id, TimeProvider? clock = null)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        var job = await db.Jobs.SingleAsync(j => j.Id == id, Ct);
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (job.Status == JobStatus.Processing) Assert.True(job.LockedUntil <= now);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), now);
        await db.SaveChangesAsync(Ct);
        var handler = new PersonalDataExportDeliveryEmailJobHandler(db, _pdf, _mail,
            new() { MaxAttempts = 3, LockDurationMinutes = 5 }, new(),
            NullLogger<PersonalDataExportDeliveryEmailJobHandler>.Instance, clock);
        await handler.HandleAsync(job, Ct);
        if (job.Status == JobStatus.Pending) await db.SaveChangesAsync(Ct);
        await db.Entry(job).ReloadAsync(Ct);
        if (job.Status == JobStatus.Processing)
        {
            job.MarkAsCompleted();
            await db.SaveChangesAsync(Ct);
        }
    }

    private static async Task AssertOneFollowUpAsync(RefTestManagementContext db, Guid id)
    {
        var flag = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.StreamId == id.ToString() &&
            e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct);
        Assert.Equal("System", flag.ActorName);
        Assert.Empty(flag.ActorEmail);
        Assert.Equal("""{"followUpRequired":true}""", flag.Data);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.StreamId == id.ToString() &&
            e.Type == PersonalDataExportDeliveredEvent.EventType, Ct));
    }

    private static async Task AssertUnknownOutcomeAsync(RefTestManagementContext db, Guid requestId, Guid jobId)
    {
        Assert.Equal(JobStatus.Failed, await db.Jobs.Where(j => j.Id == jobId).Select(j => j.Status).SingleAsync(Ct));
        Assert.Empty(await db.PersonalDataExportRequests.Where(r => r.Id == requestId).Select(r => r.Email).SingleAsync(Ct));
        var failure = await db.AuditEvents.SingleAsync(e => e.StreamId == requestId.ToString() &&
            e.Type == PersonalDataExportDeliveryFailedEvent.EventType, Ct);
        Assert.False(failure.Data!.Contains(Address, StringComparison.OrdinalIgnoreCase));
        using var data = JsonDocument.Parse(failure.Data);
        Assert.True(data.RootElement.GetProperty("terminal").GetBoolean());
        Assert.Equal("DeliveryOutcomeUnknown", data.RootElement.GetProperty("failureCode").GetString());
        await AssertOneFollowUpAsync(db, requestId);
    }

    [Fact]
    public async Task ExpiringAtTheEndOfRenderingDisarmsTheUnchangedJobBeforeHandoff()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var (requestId, jobId) = await SeedAsync(database);
        var clock = new GroupStoreFixture(database) { Now = _now.Date.AddDays(1) };
        _pdf.DuringRender = () =>
        {
            // No competing write. A matching version does not extend the worker's lease.
            clock.Now = clock.Now.AddMinutes(5);
            return Task.CompletedTask;
        };
        await DeliverAsync(database, jobId, clock);
        Assert.Equal(1, _pdf.Calls);
        Assert.Empty(_mail.Recipients);
        await AssertUnknownOutcomeAsync(database.Db, requestId, jobId);
    }

    [Fact]
    public async Task LiveDuplicateLeavesOwnerAloneAndEarlyReclaimDefersUntilTheRequestLeaseEnds()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var (requestId, jobId) = await SeedAsync(database);
        var start = _now.Date.AddDays(1);
        var duration = TimeSpan.FromMinutes(5);
        var claimedAt = start.AddSeconds(1);
        var owner = await db.Jobs.SingleAsync(Ct);
        owner.MarkAsProcessing(duration, start);
        var request = await db.PersonalDataExportRequests.SingleAsync(Ct);
        Assert.True(request.TryStartPersonalDataExportDelivery(claimedAt, duration, false));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        var clock = new GroupStoreFixture(database) { Now = start.Add(duration).AddSeconds(-1) };
        await DeliverAsync(database, await QueueAsync(database, requestId), clock);
        var live = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct);
        Assert.Equal(owner.Version, live.Version);
        Assert.Equal(JobStatus.Processing, live.Status);
        Assert.Equal(start.Add(duration), live.LockedUntil);

        // The queue lease expires a second before the request lease because the worker claimed them in order.
        clock.Now = start.Add(duration);
        await DeliverAsync(database, jobId, clock);
        var deferred = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct);
        Assert.Equal(JobStatus.Pending, deferred.Status);
        Assert.Equal(claimedAt.Add(duration), deferred.ExecuteAfter);
        Assert.Null(deferred.LockedUntil);
        var unchanged = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(request.Version, unchanged.Version);
        Assert.Equal(claimedAt, unchanged.LastDeliveryAttemptAt);
        Assert.Equal(1, unchanged.DeliveryAttemptCount);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct));

        // The column stores UTC instants. Several providers return DateTimeKind.Unspecified.
        clock.Now = DateTime.SpecifyKind(deferred.ExecuteAfter, DateTimeKind.Utc);
        await DeliverAsync(database, jobId, clock);
        Assert.Equal(0, _pdf.Calls);
        Assert.Empty(_mail.Recipients);
        await AssertUnknownOutcomeAsync(db, requestId, jobId);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("render")]
    [InlineData("handoff")]
    public async Task ConflictDisarmsDeliveryAndOnlyANewVerifiedRequestMaySendAfterPrivateResolution(string when)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var (requestId, jobId) = await SeedAsync(database);
        var conflict = ParticipantGroup.Create("Other", _now);
        conflict.Add(1, ParticipantContact.Create("Other", "Entry", Address.ToUpperInvariant()), true, false, _now);
        // Simulate legacy evidence first discovered by the worker, independently of staff write hooks.
        async Task IntroduceConflictAsync()
        {
            await using var writer = await database.Factory().CreateDbContextAsync(Ct);
            writer.Add(conflict);
            await writer.SaveChangesAsync(Ct);
        }

        if (when == "before") await IntroduceConflictAsync();
        if (when == "render") _pdf.DuringRender = IntroduceConflictAsync;
        if (when == "handoff") _mail.PrepareEmailAsync = _ => IntroduceConflictAsync();
        await DeliverAsync(database, jobId);
        _mail.PrepareEmailAsync = null;
        _pdf.DuringRender = null;
        var renders = when == "before" ? 0 : 1;
        Assert.Equal(renders, _pdf.Calls);
        Assert.Empty(_mail.Recipients);
        var marker = await db.MailboxReviewRequirements.AsNoTracking().SingleAsync(Ct);
        var request = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(marker.Id, request.MailboxReviewRequirementId);
        Assert.NotNull(request.HeldAtUtc);
        Assert.NotNull(request.VerifiedAt);
        Assert.Empty(request.Email);
        Assert.Null(request.KeyHash);
        Assert.Null(request.ProtectedDeliveryKey);
        await AssertOneFollowUpAsync(db, requestId);
        var clock = new GroupStoreFixture(database) { Now = DateTime.UtcNow.AddSeconds(1) };
        await clock.Store().ChangeAsync(new(new(conflict.Id, conflict.Version), ParticipantGroupChange.Retired), Ct);
        Assert.Equal(1, await db.ParticipantGroupMembers.CountAsync(Ct));
        Assert.Equal(0, await new EfPersonalDataExportRequestCleanup(db).ClearExpiredChallengesAsync(clock.Now, Ct));
        await DeliverAsync(database, await QueueAsync(database, requestId));
        Assert.Equal(renders, _pdf.Calls);
        Assert.Empty(_mail.Recipients);
        await AssertOneFollowUpAsync(db, requestId);

        // Exercise the post-resolution state without relying on the later staff screen.
        await using (var reviewer = await Audited(database).CreateDbContextAsync(Ct))
        {
            var held = await reviewer.PersonalDataExportRequests.SingleAsync(Ct);
            Assert.True(held.MarkPrivatelyHandled(clock.Now));
            await reviewer.SaveChangesAsync(Ct);
            var review = await reviewer.MailboxReviewRequirements.SingleAsync(Ct);
            review.Clear(clock.Now);
            reviewer.Remove(review);
            await reviewer.SaveChangesAsync(Ct);
        }
        await DeliverAsync(database, await QueueAsync(database, requestId));
        Assert.Equal(renders, _pdf.Calls);
        Assert.Empty(_mail.Recipients);
        await DeliverAsync(database, await QueueAsync(database));
        Assert.Equal(renders + 1, _pdf.Calls);
        Assert.Single(_mail.Recipients);
        Assert.Equal((byte)(renders + 1), Assert.Single(Assert.Single(_mail.Attachments.Last()).Content));
        await AssertOneFollowUpAsync(db, requestId);
    }

    [Fact]
    public async Task CleanupCannotRetireALiveLeaseEvenWhenADuplicateJobAlreadyFailed()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var (requestId, jobId) = await SeedAsync(database);
        var duplicate = DeliveryJob(requestId);
        duplicate.MarkAsPermanentlyFailed("Simulated terminal job.");
        database.Db.Add(duplicate);
        await database.Db.SaveChangesAsync(Ct);
        var checkedLease = false;
        _pdf.DuringRender = async () =>
        {
            await using var db = await Audited(database).CreateDbContextAsync(Ct);
            Assert.Equal(0, await new EfPersonalDataExportRequestCleanup(db).ClearExpiredChallengesAsync(_now, Ct));
            var current = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
            Assert.NotNull(current.LastDeliveryAttemptAt);
            Assert.False(string.IsNullOrEmpty(current.Email));
            checkedLease = true;
        };
        await DeliverAsync(database, jobId);
        Assert.True(checkedLease);
        Assert.Equal(1, _pdf.Calls);
        Assert.Single(_mail.Recipients);
        Assert.True(await database.Db.AuditEvents.AnyAsync(e => e.Type == PersonalDataExportDeliveredEvent.EventType, Ct));
    }

    [Theory]
    [InlineData("reclaim")]
    [InlineData("provider")]
    [InlineData("unclassified")]
    public async Task UncertainDeliveryIsTerminalAndADuplicateNeverRetriesTheProvider(string cause)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var (requestId, jobId) = await SeedAsync(database, abandoned: cause == "reclaim");
        _mail.Failure = cause switch
        {
            "provider" => new EmailException(Address) { ConfirmedRejection = false },
            "unclassified" => new InvalidOperationException("Simulated response loss."),
            _ => null
        };
        await DeliverAsync(database, jobId);
        await AssertUnknownOutcomeAsync(db, requestId, jobId);
        _mail.Failure = null;
        await DeliverAsync(database, await QueueAsync(database, requestId));
        Assert.Equal(cause == "reclaim" ? 0 : 1, _mail.Recipients.Count);
        Assert.Equal(_mail.Recipients.Count, _pdf.Calls);
        await AssertOneFollowUpAsync(db, requestId);
    }

    [Fact]
    public async Task ConfirmedProviderRejectionMayRetryOnlyWithANewlyRenderedDocument()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var (requestId, jobId) = await SeedAsync(database);
        _mail.Failure = new EmailException(Address) { ConfirmedRejection = true };
        await Assert.ThrowsAsync<PersonalDataExportDeliveryException>(() => DeliverAsync(database, jobId));
        var request = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.False(string.IsNullOrEmpty(request.Email));
        Assert.Null(request.LastDeliveryAttemptAt);
        Assert.Equal(1, request.DeliveryAttemptCount);
        var job = await db.Jobs.SingleAsync(Ct);
        job.MarkAsFailed("Confirmed rejection.", 3);
        await db.SaveChangesAsync(Ct);
        _mail.Failure = null;
        await DeliverAsync(database, jobId);
        await DeliverAsync(database, await QueueAsync(database, requestId));
        Assert.Equal(2, _pdf.Calls);
        Assert.Equal(2, _mail.Recipients.Count);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == PersonalDataExportDeliveredEvent.EventType, Ct));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct));
    }
}
