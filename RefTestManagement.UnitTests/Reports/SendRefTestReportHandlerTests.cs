using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SendRefTestReportHandlerTests
{
    private static readonly DateTime Now = new(2026, 10, 10, 10, 11, 12, DateTimeKind.Utc);

    [Fact]
    public async Task NoRefTestsDoesNotEnqueueAJob()
    {
        var queue = new RecordingQueue();
        var handler = CreateHandler([], ["staff@example.org"], queue);

        var outcome = await handler.HandleAsync([Guid.NewGuid()], CancellationToken.None);

        Assert.Equal(SendRefTestReportFailure.NoRefTests, outcome.Failure);
        Assert.Equal(0, outcome.RefTestCount);
        Assert.Empty(queue.Payloads);
    }

    [Fact]
    public async Task NoRecipientsDoesNotEnqueueAJob()
    {
        var queue = new RecordingQueue();
        var handler = CreateHandler([Snapshot(Guid.NewGuid(), 90)], [], queue);

        var outcome = await handler.HandleAsync([Guid.NewGuid()], CancellationToken.None);

        Assert.Equal(SendRefTestReportFailure.NoRecipients, outcome.Failure);
        Assert.Equal(1, outcome.RefTestCount);
        Assert.Empty(queue.Payloads);
    }

    [Fact]
    public async Task CreatesTheExpectedPayloadAndQueuesIt()
    {
        var refTestId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var queue = new RecordingQueue();
        var handler = CreateHandler(
            [Snapshot(refTestId, 80), Snapshot(secondId, 79)],
            ["staff@example.org"],
            queue);

        var outcome = await handler.HandleAsync([refTestId, secondId], CancellationToken.None);

        Assert.Equal(SendRefTestReportFailure.None, outcome.Failure);
        Assert.Equal(2, outcome.RefTestCount);
        Assert.Equal(1, outcome.RecipientCount);
        var payload = Assert.Single(queue.Payloads);
        Assert.Equal(1, payload.Version);
        Assert.Equal(["staff@example.org"], payload.RecipientEmails);
        Assert.Equal("2026-10-10 10:11:12", payload.Timestamp);
        Assert.Collection(payload.RefTests,
            first =>
            {
                Assert.Equal(refTestId, first.RefTestId);
                Assert.True(first.Passed);
                Assert.Equal(80, first.ScoringPolicy!.Rules.PassingPercentage);
                Assert.NotNull(first.CompletionId);
                Assert.Equal(RefTestStatus.Completed, first.Status);
            },
            second => Assert.False(second.Passed));
    }

    [Fact]
    public async Task EnqueueFailureIsReturnedForTheTransportToLog()
    {
        var exception = new InvalidOperationException("queue unavailable");
        var queue = new RecordingQueue { Exception = exception };
        var id = Guid.NewGuid();
        var handler = CreateHandler([Snapshot(id, 90)], ["staff@example.org"], queue);

        var outcome = await handler.HandleAsync([id], CancellationToken.None);

        Assert.Equal(SendRefTestReportFailure.EnqueueFailed, outcome.Failure);
        Assert.Same(exception, outcome.Exception);
        Assert.Equal(1, outcome.RefTestCount);
    }

    [Fact]
    public async Task RequestedCancellationIsNotConvertedToAnEnqueueFailure()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var queue = new RecordingQueue { Exception = new OperationCanceledException() };
        var id = Guid.NewGuid();
        var handler = CreateHandler([Snapshot(id, 90)], ["staff@example.org"], queue);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handler.HandleAsync([id], cancellation.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeldOrMissingSelectionPreventsAllRecipientsAndAllRows(bool held)
    {
        var visible = Snapshot(Guid.NewGuid(), 75);
        var blocked = Snapshot(Guid.NewGuid(), 80) with { ScoreReleased = false };
        var queue = new RecordingQueue();
        var handler = CreateHandler(held ? [visible, blocked] : [visible], ["one@example.invalid", "two@example.invalid"], queue);
        var outcome = await handler.HandleAsync([visible.RefTestId, blocked.RefTestId], TestContext.Current.CancellationToken);
        Assert.Equal(SendRefTestReportFailure.Withheld, outcome.Failure);
        Assert.Empty(queue.Payloads);
    }

    private static SendRefTestReportHandler CreateHandler(
        IReadOnlyList<RefTestReportSnapshot> snapshots,
        string[] recipients,
        RecordingQueue queue) =>
        new(
            new StaticDataSource(snapshots),
            queue,
            new ReportConfiguration { RecipientEmails = recipients },
            new FixedTimeProvider(Now));

    private static RefTestReportSnapshot Snapshot(Guid id, int percentage) =>
        new(
            id,
            "Season 2026",
            "Ada",
            "Lovelace",
            Now.AddMinutes(-10),
            Now,
            8,
            10,
            percentage,
            100,
            percentage,
            "en",
            TimeSpan.FromMinutes(10),
            RefTestStatus.Completed,
            new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, Now, 1),
            percentage >= 80,
            Guid.NewGuid(), ScoreReleased: true);

    private sealed class StaticDataSource(IReadOnlyList<RefTestReportSnapshot> snapshots)
        : IRefTestReportDataSource
    {
        public Task<IReadOnlyList<RefTestReportSnapshot>> GetAsync(
            IReadOnlyCollection<Guid> refTestIds,
            CancellationToken cancellationToken) =>
            Task.FromResult(snapshots);
    }

    private sealed class RecordingQueue : IReportEmailJobQueue
    {
        public List<ReportEmailPayload> Payloads { get; } = [];
        public Exception? Exception { get; init; }

        public Task EnqueueAsync(ReportEmailPayload payload, CancellationToken cancellationToken)
        {
            if (Exception is not null)
                return Task.FromException(Exception);

            Payloads.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
