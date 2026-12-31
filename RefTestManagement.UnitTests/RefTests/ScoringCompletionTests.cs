using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringCompletionTests
{
    private static readonly DateTime Now = new(2031, 3, 5, 10, 0, 0, DateTimeKind.Utc);

    private static RefTest Start(Guid title, int threshold)
    {
        var policy = RefTestScoringPolicy.Confirm(new() { PassingPercentage = threshold }, Now);
        var attempt = RefTest.Create(title, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, true, now: Now, scoringPolicy: policy);
        attempt.FreezePublication(RefTestPublicationDefaults.Freeze(false, Now));
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        return attempt;
    }

    [Theory]
    [InlineData(70, true)]
    [InlineData(75, true)]
    [InlineData(80, false)]
    public void StoredPointsAndVerdictSurviveOnlyUntilReset(int threshold, bool pass)
    {
        foreach (var hard in new[] { false, true })
        {
            var attempt = Start(Guid.NewGuid(), threshold);
            var policy = attempt.ScoringPolicy;
            Assert.Throws<InvalidOperationException>(() => attempt.Complete(0, 0, 0, 0, [], [], [], now: Now));
            Assert.Equal(RefTestStatus.InProgress, attempt.Status);
            Assert.Null(attempt.Passed);
            // The upstream display string must never override the exact 3/4 ratio.
            attempt.Complete(0, 3, 4, 99, [], [], [], now: Now);
            Assert.Equal(75, attempt.Percentage);
            Assert.Equal(pass, attempt.Passed);
            Assert.NotNull(attempt.CompletionId);
            Assert.Throws<InvalidOperationException>(() => ScoringResults.Verify(true, 75, policy,
                !pass, attempt.CompletionId, 3, 4));

            if (hard)
                attempt.HardReset(Now);
            else
                attempt.SoftReset();
            Assert.Equal(policy, attempt.ScoringPolicy);
            Assert.Null(attempt.CompletionId);
            Assert.Null(attempt.PublicationKey);
            Assert.Null(attempt.Passed);
            Assert.Null(attempt.Percentage);
        }
    }

    [Theory]
    [InlineData(RefTestCompletionSource.Participant)]
    [InlineData(RefTestCompletionSource.ExpirationService)]
    public async Task CompetingCompletionsCommitOneDecisionAndOneOwedEmail(RefTestCompletionSource winner)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var first = fixture.CreateDbContext();
        await using var second = fixture.CreateDbContext();
        var title = RefTestTitle.Create("Scoring");
        var attempt = Start(title.Id, 75);
        first.AddRange(title, attempt);
        await first.SaveChangesAsync(Cancellation);
        var stale = await second.RefTests.SingleAsync(Cancellation);
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (_, args) =>
        {
            Assert.Equal(attempt.ScoringPolicy, args[2]);
            return Task.FromResult(new ScoreCalculation(0, 3, 1, 4, 75, ["q"], []));
        };
        var published = 0;
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (_, _) =>
        {
            published++;
            return Task.CompletedTask;
        };
        var handler = new CompleteRefTestHandler(questions, subscriptions, new(), fixture);
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        EfRefTestUnitOfWork Work(RefTestManagementContext db) =>
            new(db, new JobEnqueueService(db, protection, NullLogger<JobEnqueueService>.Instance, fixture));
        await handler.HandleAsync(attempt, [], "en", winner, Work(first), Cancellation);
        var loser = winner == RefTestCompletionSource.Participant
            ? RefTestCompletionSource.ExpirationService : RefTestCompletionSource.Participant;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            handler.HandleAsync(stale, [], "en", loser, Work(second), Cancellation));
        await using var read = fixture.CreateDbContext();
        var result = await read.RefTests.SingleAsync(Cancellation);
        Assert.True(result.Passed);
        Assert.Equal(attempt.CompletionId, result.CompletionId);
        Assert.Equal(result.CompletionId, result.PublicationKey);
        Assert.Equal(1, published);
        var delivery = await read.ResultDeliveryIntents.SingleAsync(Cancellation);
        Assert.Equal(result.CompletionId, delivery.CompletionKey);
        Assert.Equal(PublicationContent.Score, delivery.Content);
        var job = await read.Jobs.SingleAsync(j => j.JobType == JobType.ResultEmail, Cancellation);
        using var wire = System.Text.Json.JsonDocument.Parse(job.Payload);
        var data = wire.RootElement;
        Assert.Equal(5, data.EnumerateObject().Count());
        Assert.Equal(2, data.GetProperty("version").GetInt32());
        Assert.Equal(result.Id, data.GetProperty("refTestId").GetGuid());
        Assert.Equal(delivery.Id, data.GetProperty("intentId").GetGuid());
        Assert.Equal(delivery.CompletionKey, data.GetProperty("completionId").GetGuid());
        Assert.Equal((int)delivery.Content, data.GetProperty("content").GetInt32());
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "RefTestCompleted", Cancellation));
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "RefTestPublished", Cancellation));
    }
}
