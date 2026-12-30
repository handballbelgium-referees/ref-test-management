using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionConcurrencyTests
{
    [Fact]
    public async Task Rejected_consent_and_expired_links_leave_the_roster_open()
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1, accept: false);
        await using var context = fixture.CreateDbContext();
        await Assert.ThrowsAsync<RefTestValidationException>(() => StartAsync(context, credentials[0], fixture));
        fixture.Now = fixture.Now.AddDays(8);
        await Assert.ThrowsAsync<RefTestExpiredException>(() => StartAsync(context, credentials[0], fixture));
        await using var read = fixture.CreateDbContext();
        Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Equal(RefTestStatus.Expired, (await read.RefTests.SingleAsync(Cancellation)).Status);
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "ExamSessionRosterLocked", Cancellation));
    }

    [Fact]
    public async Task Simultaneous_starts_commit_both_attempts_but_lock_once_and_keep_lock_on_reset()
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 2);
        await using var first = fixture.CreateDbContext();
        var winningTime = fixture.Now.AddSeconds(1);
        fixture.BeforeSave = async () =>
        {
            await using var second = fixture.CreateDbContext();
            fixture.Now = winningTime;
            await StartAsync(second, credentials[1], fixture);
            fixture.Now = winningTime.AddSeconds(1);
        };
        await StartAsync(first, credentials[0], fixture);
        await StartAsync(first, credentials[0], fixture);

        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(winningTime.UtcDateTime, session.RosterLockedAtUtc);
        Assert.Equal(2, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.InProgress, Cancellation));
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionRosterLocked", Cancellation));
        Assert.Equal(2, await read.AuditEvents.CountAsync(e => e.Type == "RefTestStarted", Cancellation));

        foreach (var test in await read.RefTests.ToListAsync(Cancellation))
            test.SoftReset();
        await read.SaveChangesAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        await Error(ExamSessionSubmissionError.Locked, () => fixture.Handler().HandleAsync(add, Cancellation));
        read.ChangeTracker.Clear();
        Assert.Equal(winningTime.UtcDateTime, (await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
    }

    [Fact]
    public async Task First_start_beats_a_stale_addition_and_rolls_back_its_entire_submission()
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        fixture.BeforeSave = async () =>
        {
            await using var start = fixture.CreateDbContext();
            await StartAsync(start, credentials[0], fixture);
        };

        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(add, Cancellation));
        await fixture.AssertSingleSubmissionAsync(1);
        Assert.NotNull((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryAdded", Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_after_a_winning_addition_rechecks_the_current_session_version_and_time(bool expires)
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        var session = await context.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        fixture.BeforeSave = async () =>
        {
            await fixture.Handler().HandleAsync(add, Cancellation);
            if (expires)
                fixture.Now = fixture.Now.AddDays(8);
        };
        if (expires)
            await Assert.ThrowsAsync<RefTestExpiredException>(() => StartAsync(context, credentials[0], fixture));
        else
            await StartAsync(context, credentials[0], fixture);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(2, await read.RefTests.CountAsync(Cancellation));
        var expected = expires ? RefTestStatus.Expired : RefTestStatus.InProgress;
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == expected, Cancellation));
        Assert.Equal(!expires, (await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc.HasValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_revalidates_credentials_and_consent_after_a_lost_write(bool rotate)
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var first = fixture.CreateDbContext();
        fixture.BeforeSave = async () =>
        {
            await using var other = fixture.CreateDbContext();
            var attempt = await other.RefTests.SingleAsync(Cancellation);
            if (rotate)
                attempt.RegenerateToken();
            else
                attempt.AcceptPrivacyNotice("different", fixture.Now.UtcDateTime);
            await other.SaveChangesAsync(Cancellation);
        };
        if (rotate)
            await Assert.ThrowsAsync<RefTestNotFoundException>(() => StartAsync(first, credentials[0], fixture));
        else
            await Assert.ThrowsAsync<RefTestValidationException>(() => StartAsync(first, credentials[0], fixture));

        await using var read = fixture.CreateDbContext();
        Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Null((await read.RefTests.SingleAsync(Cancellation)).StartedAt);
    }
}

internal static class SessionStartFixture
{
    internal static async Task<string[]> SeedAsync(ExamSessionFixture fixture, int count, bool accept = true)
    {
        await fixture.Handler().HandleAsync(Create(count), Cancellation);
        await using var context = fixture.CreateDbContext();
        var attempts = await context.RefTests.ToListAsync(Cancellation);
        foreach (var attempt in attempts)
        {
            attempt.RegenerateToken();
            if (accept)
                attempt.AcceptPrivacyNotice("v1", fixture.Now.UtcDateTime);
        }
        await context.SaveChangesAsync(Cancellation);
        return attempts.Select(attempt => attempt.GetIssuedToken()).ToArray();
    }

    internal static IRefTestSubscriptionService Subscriptions() =>
        DispatchProxy.Create<IRefTestSubscriptionService, RefTestAtomicMutationTests.NoOpSubscriptionServiceProxy>();

    internal static Task StartAsync(RefTestManagementContext context, string token, TimeProvider clock) =>
        RefTestLifecycleMutations.StartRefTestAsync(
            token, context, new RefTestExpirationConfiguration(), new PrivacyConfiguration { NoticeVersion = "v1" },
            new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock),
            Subscriptions(), Cancellation, clock);
}
