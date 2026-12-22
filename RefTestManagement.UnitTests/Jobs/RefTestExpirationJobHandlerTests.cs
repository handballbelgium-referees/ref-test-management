using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestExpirationJobHandlerTests
{
    private sealed class Factory(SqliteTestDatabase db) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => db.CreateContext();
    }

    private sealed class Clock(DateTime start) : TimeProvider
    {
        public int Minutes { get; set; } = 32;
        public override DateTimeOffset GetUtcNow() => start.AddMinutes(Minutes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpirationRejectsAnIncompleteOrImpossibleScoreAndRetriesOnce(bool incomplete)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var start = DateTime.UtcNow;
        var title = RefTestTitle.Create("Fixture");
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        test.SaveProgress(1, ["a1"], "en", start);
        context.Add(title);
        context.Add(test);
        await context.SaveChangesAsync(ct);
        var bank = new CompleteRefTestHandlerTests.FakeScoring();
        var valid = bank.Score;
        if (incomplete) bank.Questions.RemoveAt(1);
        else bank.Score = valid with { AnswerScore = 99, Percentage = 150 };
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, new Clock(start));
        var job = Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(
            new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete, test.Version)));
        await Assert.ThrowsAsync<RefTestValidationException>(() => handler.HandleAsync(job, ct));
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        Assert.Equal(["a1"], test.SelectedAnswerIds);
        Assert.Null(test.CompletedAt);
        Assert.Empty(await context.Jobs.ToListAsync(ct));
        Assert.Equal(0, recorder.Count);

        if (incomplete) bank.Questions.Add(CompleteRefTestHandlerTests.FakeScoring.Item(2));
        bank.Score = valid;
        await handler.HandleAsync(job, ct);
        await handler.HandleAsync(job, ct);
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(50, test.Percentage);
        Assert.Equal(JobType.ResultEmail, (await context.Jobs.SingleAsync(ct)).JobType);
        Assert.Equal(1, recorder.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExpirationCannotOverrideExtensionOrIssueDuplicateResults(bool duringScoring, bool restart)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var editor = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        editor.RefTestTitles.Add(title);
        var start = DateTime.UtcNow;
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        editor.RefTests.Add(test);
        await editor.SaveChangesAsync(ct);
        Job Due(long? version) => Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(
            new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete, version)));

        var clock = new Clock(start);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        async Task Extend()
        {
            test.ExtendTime(15);
            await editor.SaveChangesAsync(ct);
        }

        var extended = false;
        async Task DuringScoring()
        {
            if (!duringScoring || extended) return;
            extended = true;
            await Extend();
        }

        var handler = new RefTestExpirationJobHandler(new Factory(db), events,
            new CompleteRefTestHandlerTests.FakeScoring(DuringScoring), new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, clock);
        var original = Due(test.Version);
        if (restart)
        {
            test.SoftReset();
            test.Start("v1", start.AddMinutes(32));
            await editor.SaveChangesAsync(ct);
            clock.Minutes = 64;
            await handler.HandleAsync(original, ct);
            await editor.Entry(test).ReloadAsync(ct);
            Assert.Equal(RefTestStatus.InProgress, test.Status);
            Assert.Empty(await editor.Jobs.ToListAsync(ct));
            Assert.Equal(0, recorder.Count);
            await handler.HandleAsync(Due(test.Version), ct);
            Assert.Equal(1, recorder.Count);
            Assert.Equal(JobType.ResultEmail, (await editor.Jobs.SingleAsync(ct)).JobType);
            return;
        }

        if (!duringScoring) await Extend();
        await handler.HandleAsync(original, ct);
        Assert.Equal(45, test.MaxTimeInMinutes);
        Assert.Equal(0, recorder.Count);
        var current = Due(test.Version);
        await handler.HandleAsync(current, ct);
        Assert.Empty(await editor.Jobs.ToListAsync(ct));

        clock.Minutes = 46;
        await handler.HandleAsync(original, ct);
        await handler.HandleAsync(Due(null), ct);
        await editor.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        await handler.HandleAsync(current, ct);
        await handler.HandleAsync(current, ct);
        await editor.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(1, recorder.Count);
        Assert.Equal(JobType.ResultEmail, (await editor.Jobs.SingleAsync(ct)).JobType);
    }
}
