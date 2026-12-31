using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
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
        Assert.Equal(2, payload.Version);
        Assert.Equal(14, payload.SettingsRevision);
        Assert.Equal(ReportFormats.Both, payload.Formats);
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
    public async Task CurrentFormatsAreRequiredAsAnExactSetAndOlderRequestsUseTheServerSelection()
    {
        var id = Guid.NewGuid();
        foreach (var (formats, names) in new (ReportFormats Formats, string[] Names)[]
                 {
                     (ReportFormats.Pdf, ["PDF"]),
                     (ReportFormats.Excel, ["XLSX"]),
                     (ReportFormats.Both, ["XLSX", "PDF"])
                 })
        {
            var selection = FeatureSelection.Defaults
                .With(SettingId.FeatureReportPdf, formats.HasFlag(ReportFormats.Pdf))
                .With(SettingId.FeatureReportExcel, formats.HasFlag(ReportFormats.Excel));
            var queue = new RecordingQueue();
            var handler = CreateHandler([Snapshot(id, 80)], ["staff@example.invalid"], queue, selection);
            foreach (var expected in new string[]?[] { null, names })
            {
                var accepted = await handler.HandleAsync([id], TestContext.Current.CancellationToken, expected);
                Assert.Equal(SendRefTestReportFailure.None, accepted.Failure);
            }
            Assert.Equal(2, queue.Payloads.Count);
            Assert.All(queue.Payloads, payload =>
            {
                Assert.Equal(formats, payload.Formats);
                Assert.Equal(14, payload.SettingsRevision);
            });
        }
    }

    [Fact]
    public async Task MalformedAndStaleFormatsDoNotEnqueueOrRevealSelectionDetails()
    {
        var id = Guid.NewGuid();
        var queue = new RecordingQueue();
        var handler = CreateHandler([Snapshot(id, 80)], ["staff@example.invalid"], queue);
        foreach (var expected in new string[][] { [], ["PDF"], ["XLSX"], ["PDF", "PDF"], ["XLS"], ["PDF", "XLSX", "PDF"] })
        {
            var rejected = await handler.HandleAsync([id], TestContext.Current.CancellationToken, expected);
            Assert.Equal(SendRefTestReportFailure.FormatsStale, rejected.Failure);
            Assert.Equal(0, rejected.RefTestCount);
            Assert.Equal(0, rejected.RecipientCount);
        }

        var pdfOnly = CreateHandler([Snapshot(id, 80)], ["staff@example.invalid"], queue,
            FeatureSelection.Defaults.With(SettingId.FeatureReportExcel, false));
        var stale = await pdfOnly.HandleAsync([id], TestContext.Current.CancellationToken, ["PDF", "XLSX"]);
        Assert.Equal(SendRefTestReportFailure.FormatsStale, stale.Failure);
        Assert.Empty(queue.Payloads);
    }

    [Theory]
    [InlineData(SettingId.FeatureRequestReports)]
    [InlineData(SettingId.FeatureDispatchReports)]
    public async Task DirectReportRequestsRequireBothAdmissionAndDispatch(SettingId disabled)
    {
        var id = Guid.NewGuid();
        var queue = new RecordingQueue();
        var handler = CreateHandler([Snapshot(id, 80)], ["staff@example.invalid"], queue,
            FeatureSelection.Defaults.With(disabled, false));
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            handler.HandleAsync([id], TestContext.Current.CancellationToken));
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.Empty(queue.Payloads);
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
        RecordingQueue queue,
        FeatureSelection? features = null) =>
        new(
            new StaticDataSource(snapshots),
            queue,
            new ReportConfiguration { RecipientEmails = recipients },
            new FixedTimeProvider(Now),
            SettingsResolver.Resolve(SettingsBaseline.Default with
            {
                Values = SettingsBaseline.Default.Values with { Features = features ?? FeatureSelection.Defaults }
            }, 14, ImmutableDictionary<SettingId, SettingValue>.Empty));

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
