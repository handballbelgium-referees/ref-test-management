using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionAuditTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Schedule_audit_identifies_the_actor_and_scope_without_roster_or_question_data(bool individual)
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var create = Create(2);
        await fixture.Handler().HandleAsync(create with
        {
            Setup = create.Setup with { SendAutomatedInvitations = false }
        }, Cancellation);
        await using var db = fixture.CreateDbContext();
        if (individual)
        {
            var first = await db.RefTests.FirstAsync(Cancellation);
            first.RegenerateToken();
            await db.SaveChangesAsync(Cancellation);
            await PrivacyNoticeTestData.ConfirmAsync(db, first, fixture.Now.UtcDateTime);
            await using var start = fixture.CreateDbContext();
            await StartAsync(start, first.GetIssuedToken(), fixture);
        }

        var sitting = await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var attempt = await db.RefTests.AsNoTracking().FirstAsync(t => t.Status == RefTestStatus.Pending, Cancellation);
        var command = new RescheduleRefTestsCommand(individual ? attempt.Id : sitting.Id,
            individual ? attempt.Version : sitting.Version, new RefTestScheduleRequest(InvitationMode.Disabled,
                "Europe/Brussels", fixture.Now.AddDays(10).ToOffset(TimeSpan.FromHours(1)),
                Validity: TimeSpan.FromDays(7)), null, !individual);
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("name", "Test Organizer")], "test"))
            }
        };
        try
        {
            var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
            await using var work = new EfRefTestScheduleUnitOfWork(fixture, Jobs(db, fixture), protection);
            var handler = new RescheduleRefTestsHandler(work, Subscriptions(), fixture,
                new RefTestExpirationConfiguration(), _ => Task.FromResult(true));
            var review = await handler.HandleAsync(command, Cancellation);
            Assert.NotNull(review.PreviewFingerprint);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "RefTestScheduleChanged" ||
                e.Type == "ExamSessionScheduleChanged", Cancellation));
            fixture.Now = fixture.Now.AddMinutes(2);
            var confirmation = command with { PreviewFingerprint = review.PreviewFingerprint };
            Assert.True((await handler.HandleAsync(confirmation, Cancellation)).Applied);
        }
        finally
        {
            accessor.HttpContext = null;
        }

        var events = await db.AuditEvents.Where(e => e.Type == "RefTestScheduleChanged" ||
            e.Type == "ExamSessionScheduleChanged").ToListAsync(Cancellation);
        Assert.Equal(individual ? 1 : 3, events.Count);
        Assert.Contains(events, e => e.StreamId == attempt.Id.ToString());
        Assert.Equal(!individual, events.Any(e => e.StreamId == sitting.Id.ToString()));
        foreach (var entry in events)
        {
            Assert.Equal("Test Organizer", entry.ActorName);
            Assert.Equal(fixture.Now.UtcDateTime, entry.Timestamp);
            Assert.DoesNotContain(attempt.Email, entry.Data!);
            Assert.DoesNotContain(attempt.Token, entry.Data!);
            Assert.DoesNotContain(attempt.QuestionIds[0], entry.Data!);
            using var json = System.Text.Json.JsonDocument.Parse(entry.Data!);
            var data = json.RootElement;
            Assert.Equal(2, data.GetProperty("revision").GetInt64());
            Assert.Equal("UTC", data.GetProperty("old").GetProperty("timeZoneId").GetString());
            Assert.Equal("Europe/Brussels", data.GetProperty("new").GetProperty("timeZoneId").GetString());
            Assert.Equal(attempt.StartBeforeUtc, data.GetProperty("old").GetProperty("startBeforeUtc").GetDateTime());
            Assert.Equal(command.Schedule.OpensAt!.Value.UtcDateTime.AddDays(7),
                data.GetProperty("new").GetProperty("startBeforeUtc").GetDateTime());
            if (entry.Type == "RefTestScheduleChanged")
                Assert.Equal(individual, data.GetProperty("isOverride").GetBoolean());
            else
                Assert.Equal(2, data.GetProperty("affectedCount").GetInt32());
        }
    }

    [Fact]
    public async Task Anonymous_start_and_token_withdrawal_keep_session_events_anonymous_and_other_entries_intact()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 2 };
        var credentials = await SeedAsync(fixture, 2);
        await using var context = fixture.CreateDbContext();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        try
        {
            await StartAsync(context, credentials[0], fixture);
            var started = await context.AuditEvents.SingleAsync(e => e.Type == "RefTestStarted", Cancellation);
            Assert.Equal(Participant.Email, started.ActorEmail);
            var keys = new EphemeralDataProtectionProvider();
            var requests = new PrivacyWithdrawalRequestService(context, Jobs(context, fixture),
                new PersonalDataExportKeyProtection(keys), new RefTestSessionTokenService(keys, fixture),
                new PrivacyChallengeConfiguration(), new BackgroundJobConfiguration(),
                NullLogger<PrivacyWithdrawalRequestService>.Instance, fixture);
            Assert.True(await requests.RequestForParticipantAsync(credentials[0], Cancellation));
        }
        finally
        {
            accessor.HttpContext = null;
        }

        Assert.False(await context.ExamSessionEntries.AnyAsync(e => e.Disposition != ExamEntryDisposition.Active, Cancellation));
        Assert.False(await context.AuditEvents.AnyAsync(e => e.Type == "ExamSessionEntryWithdrawn", Cancellation));
        var job = await context.Jobs.SingleAsync(j => j.JobType == JobType.PrivacyWithdrawalBatch, Cancellation);
        var services = new ServiceCollection();
        services.AddScoped(_ => fixture.CreateDbContext());
        services.AddScoped<IRefTestPrivacyErasureService>(sp =>
            new RefTestPrivacyErasureService(sp.GetRequiredService<RefTestManagementContext>(), fixture));
        services.AddSingleton(Subscriptions());
        using var provider = services.BuildServiceProvider();
        var worker = new PrivacyWithdrawalBatchJobHandler(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PrivacyWithdrawalBatchJobHandler>.Instance);
        await worker.HandleAsync(job, Cancellation);

        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.SingleAsync(Cancellation);
        var attempt = await read.RefTests.SingleAsync(Cancellation);
        Assert.True(attempt.IsAnonymized);
        var failed = await read.ExamSessionEntries.SingleAsync(e => e.Failure != null, Cancellation);
        Assert.True(failed.CanRetry(fixture.Now.UtcDateTime));
        Assert.NotNull(failed.EmailLookupKey);
        var withdrawn = await read.ExamSessionEntries.SingleAsync(e => e.Disposition == ExamEntryDisposition.Withdrawn, Cancellation);
        Assert.Equal(attempt.ExamSessionEntryId, withdrawn.Id);
        var events = await read.AuditEvents.Where(e => e.Type.StartsWith("ExamSession")).ToListAsync(Cancellation);
        Assert.Equal(session.Id.ToString(), Assert.Single(events, e => e.Type == "ExamSessionRosterLocked").StreamId);
        Assert.Equal(withdrawn.Id.ToString(), Assert.Single(events, e => e.Type == "ExamSessionEntryWithdrawn").StreamId);
        Assert.All(events, e =>
        {
            Assert.Equal("System", e.ActorName);
            Assert.Empty(e.ActorEmail);
            Assert.DoesNotContain(Participant.Email, e.Data ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Participant.Email, e.Headers ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(failed.ProtectedMatch!, e.Data ?? "");
        });
        var redacted = await read.AuditEvents.SingleAsync(e => e.Type == "RefTestStarted", Cancellation);
        Assert.Equal(AuditPiiRedactor.RedactedValue, redacted.ActorEmail);
        Assert.Equal(AuditPiiRedactor.RedactedValue, redacted.ActorName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_first_start_cannot_flush_a_lock_or_audit_on_a_later_save(bool databaseFailure)
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        Exception failure = databaseFailure ? new DbUpdateException("Injected start failure.")
            : new InvalidOperationException("Injected audit failure.");
        fixture.BeforeSave = () => throw failure;
        await Assert.ThrowsAsync(failure.GetType(), () => StartAsync(context, credentials[0], fixture));
        await context.SaveChangesAsync(Cancellation);

        await using var read = fixture.CreateDbContext();
        Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Null((await read.RefTests.SingleAsync(Cancellation)).StartedAt);
        Assert.False(await read.AuditEvents.AnyAsync(e =>
            e.Type == "ExamSessionRosterLocked" || e.Type == "RefTestStarted", Cancellation));
    }

    [Fact]
    public async Task Erasure_rollback_after_the_first_save_leaves_no_withdrawal_or_audit()
    {
        using var fixture = new ExamSessionFixture();
        await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        var attempt = await context.RefTests.SingleAsync(Cancellation);
        fixture.BeforeSave = () =>
        {
            fixture.BeforeSave = () => throw new InvalidOperationException("Injected redaction failure.");
            return Task.CompletedTask;
        };
        var service = new RefTestPrivacyErasureService(context, fixture);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EraseAsync(attempt, ErasureInitiator.Participant, Cancellation));
        await context.SaveChangesAsync(Cancellation);

        await using var read = fixture.CreateDbContext();
        Assert.False((await read.RefTests.SingleAsync(Cancellation)).IsAnonymized);
        Assert.Equal(ExamEntryDisposition.Active, (await read.ExamSessionEntries.SingleAsync(Cancellation)).Disposition);
        Assert.Equal(JobStatus.Pending, (await read.Jobs.SingleAsync(Cancellation)).Status);
        Assert.False(await read.AuditEvents.AnyAsync(e =>
            e.Type == "ExamSessionEntryWithdrawn" || e.Type == "RefTestAnonymized", Cancellation));
        await service.EraseAsync(attempt, ErasureInitiator.Participant, Cancellation);
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryWithdrawn", Cancellation));
    }

    [Fact]
    public async Task Bulk_deletion_does_not_save_a_previous_failed_erasure_or_its_audit()
    {
        using var fixture = new ExamSessionFixture();
        await SeedAsync(fixture, 2);
        await using var context = fixture.CreateDbContext();
        var ids = await context.RefTests.Select(t => t.Id).ToArrayAsync(Cancellation);
        fixture.BeforeSave = () => throw new DbUpdateException("Injected first deletion failure.");
        var result = await RefTestDeletionHandler.HandleAsync(ids, t => t.Id,
            new EfRefTestUnitOfWork(context, Jobs(context, fixture)),
            new RefTestPrivacyErasureService(context, fixture), Subscriptions(), Cancellation);
        Assert.Single(result.Failures);
        Assert.Equal(ids[1], Assert.Single(result.Deleted));

        await using var read = fixture.CreateDbContext();
        var remaining = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(ids[0], remaining.Id);
        Assert.False(remaining.IsAnonymized);
        var active = await read.ExamSessionEntries.SingleAsync(e => e.Disposition == ExamEntryDisposition.Active, Cancellation);
        Assert.Equal(remaining.ExamSessionEntryId, active.Id);
        var removed = await read.ExamSessionEntries.SingleAsync(e => e.Disposition == ExamEntryDisposition.Removed, Cancellation);
        var audit = await read.AuditEvents.SingleAsync(e => e.Type == "ExamSessionEntryRemoved", Cancellation);
        Assert.Equal(removed.Id.ToString(), audit.StreamId);
        Assert.Equal(1, await read.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Cancellation));
    }

    private static JobEnqueueService Jobs(RefTestManagementContext context, ExamSessionFixture fixture) =>
        new(context, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, fixture);
}
