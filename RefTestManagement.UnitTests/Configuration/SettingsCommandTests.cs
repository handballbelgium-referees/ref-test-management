using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsCommandTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly SettingsHostStatus Healthy = new(true, false, 1, 1, 1, 1, 10, 5, false);
    private static readonly SettingsChange[] Batch =
    [
        new(SettingId.BatchSize, new(Number: 24)),
        new(SettingId.EnabledLanguages, new(Languages: ["fr", "en"]))
    ];

    [Fact]
    public async Task FeatureConfirmationBindsTheExactReviewedChoicesAndProjectedDependencies()
    {
        using var fixture = new Fixture();
        var editor = fixture.Editor();
        SettingsChange[] changes =
        [
            .. Batch, new(SettingId.FeatureCreateStandalone, new(Flag: false)),
            new(SettingId.FeatureDispatchReports, new(Flag: false))
        ];
        var preview = await editor.PreviewAsync(0, changes, Cancellation);
        Assert.Equal(1, preview.Projected.LastReportPauseRevision);
        Assert.Equal(2, preview.FeatureChanges.Count(change => change.Direct));
        var batch = preview.FeatureChanges.Single(change => change.Id == SettingId.FeatureCreateBatch);
        Assert.False(batch.Direct);
        Assert.True(batch.Before.Available);
        Assert.False(batch.After.Available);
        Assert.True(batch.After.Configured);
        Assert.Equal(SettingId.FeatureCreateStandalone, Assert.Single(batch.After.BlockedBy));
        Assert.NotNull(preview.Queues);
        await RejectAsync("INVALID_PREVIEW", () =>
            editor.ApplyAsync(0, [.. changes, new(SettingId.FeatureCreateBatch, new(Flag: false))],
                preview.Confirmation, Cancellation));
        await RejectAsync("REPORT_FORMAT_REQUIRED", () => editor.PreviewAsync(0,
            [.. changes, new(SettingId.FeatureReportPdf, new(Flag: false)),
             new(SettingId.FeatureReportExcel, new(Flag: false))], Cancellation));
        await fixture.AssertWritesAsync(0);
        var saved = await editor.ApplyAsync(0, [.. changes.Reverse()], preview.Confirmation, Cancellation);
        Assert.Equal(preview.Projected.LastReportPauseRevision, saved.LastReportPauseRevision);
        Assert.False(saved.Overrides.ContainsKey(SettingId.FeatureCreateBatch));

        var restored = await editor.PreviewAsync(1, [new(SettingId.FeatureCreateStandalone, null)], Cancellation);
        Assert.Null(restored.Queues);
        Assert.Equal(1, restored.Projected.LastReportPauseRevision);
        Assert.True(restored.FeatureChanges.Single(change => change.Id == SettingId.FeatureCreateBatch).After.Available);
        await fixture.AssertWritesAsync(1);
    }

    [Fact]
    public async Task MixedActionsCommitExactlyWhatWasReviewedAndReplayCannotWriteAgain()
    {
        using var fixture = new Fixture();
        await fixture.Store.CommitAsync(0, [new(SettingId.PassingPercentage, new(Number: 70))], Cancellation);
        var editor = fixture.Editor();
        SettingsChange[] changes =
        [
            .. Batch, new(SettingId.PassingPercentage, null),
            new(SettingId.ScheduledDelayMinutes, new(Number: 0)), new(SettingId.NegativeScore, new(Flag: false))
        ];
        var preview = await editor.PreviewAsync(1, changes, Cancellation);
        Assert.Equal(70, preview.Current.Values.Scoring.PassingPercentage);
        Assert.Equal(80, preview.Projected.Values.Scoring.PassingPercentage);
        Assert.Equal(fixture.Clock.Now.UtcDateTime.AddMinutes(5), preview.ExpiresAtUtc);
        Assert.DoesNotContain(preview.Confirmation, preview.ToString());
        await fixture.AssertWritesAsync(1);

        var saved = await editor.ApplyAsync(1, [.. changes.Reverse()], preview.Confirmation, Cancellation);
        Assert.Equal(2, saved.Revision);
        Assert.Equal(preview.Projected.Revision, saved.Revision);
        Assert.Empty(SettingsCommit.Differences(preview.Projected, saved));
        Assert.False(saved.Overrides.ContainsKey(SettingId.PassingPercentage));
        Assert.Equal(0, saved.Overrides[SettingId.ScheduledDelayMinutes].Number);
        Assert.False(saved.Overrides[SettingId.NegativeScore].Flag);
        Assert.Equal(new[] { "fr", "en" }, saved.Values.EnabledLanguages);
        await RejectAsync("STALE", () => editor.ApplyAsync(1, changes, preview.Confirmation, Cancellation));
        await RejectAsync("NO_CHANGE", () => editor.PreviewAsync(2, changes, Cancellation));
        await fixture.AssertWritesAsync(2);
    }

    [Fact]
    public async Task InvalidAndNoOpBatchesNeverIssueAPreviewOrConsumeARevision()
    {
        using var fixture = new Fixture();
        var editor = fixture.Editor();
        await RejectAsync("STALE", () => editor.PreviewAsync(-1, Batch, Cancellation));
        await RejectAsync("STALE", () => editor.PreviewAsync(1, Batch, Cancellation));
        await RejectAsync("EMPTY", () => editor.PreviewAsync(0, [], Cancellation));
        await RejectAsync("NO_CHANGE", () => editor.PreviewAsync(0, [new(SettingId.BatchSize, null)], Cancellation));
        await RejectAsync("DUPLICATE", () => editor.PreviewAsync(0, [.. Batch, Batch[0]], Cancellation));
        await RejectAsync("TYPE", () => editor.PreviewAsync(0, [new(SettingId.BatchSize, new(Flag: true))], Cancellation));
        await RejectAsync("SCORING", () => editor.PreviewAsync(0,
            [.. Batch, new(SettingId.InCorrect, new(Number: 0))], Cancellation));
        await fixture.AssertWritesAsync(0);
    }

    [Fact]
    public async Task TokenRejectsAnotherActorChangedLanguageOrderChangedActionsAndTampering()
    {
        using var fixture = new Fixture();
        var editor = fixture.Editor();
        var preview = await editor.PreviewAsync(0, Batch, Cancellation);
        var confirmation = preview.Confirmation;
        await RejectAsync("INVALID_PREVIEW", () =>
            fixture.Editor(actor: "other-editor").ApplyAsync(0, Batch, confirmation, Cancellation));
        await RejectAsync("INVALID_PREVIEW", () => editor.ApplyAsync(0,
            [Batch[0], new(SettingId.EnabledLanguages, new(Languages: ["en", "fr"]))], confirmation, Cancellation));
        await RejectAsync("INVALID_PREVIEW", () => editor.ApplyAsync(0, [Batch[0]], confirmation, Cancellation));
        await RejectAsync("INVALID_PREVIEW", () => editor.ApplyAsync(0, Batch, confirmation.Insert(1, "!"), Cancellation));
        await RejectAsync("INVALID_PREVIEW", () => editor.ApplyAsync(0, Batch, new string('x', 4097), Cancellation));
        await fixture.AssertWritesAsync(0);
    }

    [Fact]
    public async Task UnchangedRevisionStillRequiresTheSameInheritedInputsAndHostInventory()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Editor().PreviewAsync(0, Batch, Cancellation);
        var original = SettingsBaseline.Default;
        foreach (var changed in new[]
        {
            original with { PhraseLanguage = "fr" },
            original with { Locks = original.Locks.Add(SettingId.ScheduledDelayMinutes) },
            original with { Values = original.Values with { DelayMinutes = 1 } },
            original with { Values = original.Values with
                { Features = original.Values.Features.With(SettingId.FeatureRequestResults, false) } },
            original with { ExpectedHosts = ["Api", "Worker"] }
        })
        {
            var other = fixture.Editor(baseline: changed);
            await RejectAsync("INVALID_PREVIEW", () => other.ApplyAsync(0, Batch, preview.Confirmation, Cancellation));
        }
        await fixture.AssertWritesAsync(0);
    }

    [Fact]
    public async Task LossOfMonitoringOrLiveAuthorizationBlocksTheWriteIncludingExpiryDuringARecheck()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Editor().PreviewAsync(0, Batch, Cancellation);
        var calls = 0;
        var revoked = fixture.Editor(authorize: _ => Task.FromResult(++calls == 1));
        await RejectAsync("FORBIDDEN", () => revoked.ApplyAsync(0, Batch, preview.Confirmation, Cancellation));
        Assert.Equal(2, calls);
        await RejectAsync("FORBIDDEN", () => fixture.Editor(actor: " ").PreviewAsync(0, Batch, Cancellation));
        await RejectAsync("FORBIDDEN", () => fixture.Editor(authorize: _ =>
            throw new InvalidOperationException("synthetic-marker")).PreviewAsync(0, Batch, Cancellation));

        fixture.Health = Healthy with { CanEdit = false };
        await RejectAsync("HOSTS", () => fixture.Editor().ApplyAsync(0, Batch, preview.Confirmation, Cancellation));
        fixture.Health = Healthy;
        var checks = 0;
        var delayed = fixture.Editor(authorize: _ =>
        {
            if (++checks == 2)
                fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5);
            return Task.FromResult(true);
        });
        await RejectAsync("EXPIRED", () => delayed.ApplyAsync(0, Batch, preview.Confirmation, Cancellation));
        await fixture.AssertWritesAsync(0);
    }

    [Fact]
    public async Task HostCoverageLostDuringTheFinalGrantLookupBlocksTheSave()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Editor().PreviewAsync(0, Batch, Cancellation);
        var checks = 0;
        var editor = fixture.Editor(authorize: _ =>
        {
            if (++checks == 2)
                fixture.Health = Healthy with { CanEdit = false, Reporting = 0 };
            return Task.FromResult(true);
        });

        await RejectAsync("HOSTS", () => editor.ApplyAsync(0, Batch, preview.Confirmation, Cancellation));
        await fixture.AssertWritesAsync(0);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    public async Task WinnerBetweenReloadAndSaveCannotBeOverwritten(long revision)
    {
        using var fixture = new Fixture();
        if (revision == 1)
            await fixture.Store.CommitAsync(0, [new(SettingId.BatchSize, new(Number: 15))], Cancellation);
        var winner = fixture.Editor(actor: "other-editor");
        SettingsChange[] other = [new(SettingId.BatchSize, new(Number: 33))];
        var firstPreview = await winner.PreviewAsync(revision, other, Cancellation);
        var secondPreview = await fixture.Editor().PreviewAsync(revision, Batch, Cancellation);
        var checks = 0;
        var loser = fixture.Editor(authorize: async ct =>
        {
            // A second context commits after the losing context loaded its row, before SaveChanges.
            if (++checks == 2)
                await winner.ApplyAsync(revision, other, firstPreview.Confirmation, ct);
            return true;
        });
        await RejectAsync("STALE", () => loser.ApplyAsync(revision, Batch, secondPreview.Confirmation, Cancellation));
        var saved = await fixture.Store.ReadAsync(Cancellation);
        Assert.Equal(33, saved.Values.BatchSize);
        Assert.False(saved.Overrides.ContainsKey(SettingId.EnabledLanguages));
        await fixture.AssertWritesAsync(revision + 1);
    }

    private static async Task RejectAsync(string code, Func<Task> operation)
    {
        var error = await Assert.ThrowsAsync<SettingsValidationException>(operation);
        Assert.Equal(code, error.Code);
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
        private readonly IDataProtector _protector = new EphemeralDataProtectionProvider()
            .CreateProtector("SettingsCommandTests");

        internal TestClock Clock { get; } = new();
        internal SettingsHostStatus Health { get; set; } = Healthy;
        internal EfSettingsStore Store => new(SettingsTestFactory.Audited(_database), SettingsBaseline.Default);

        internal ChangeSettingsHandler Editor(string actor = "editor", SettingsBaseline? baseline = null,
            Func<CancellationToken, Task<bool>>? authorize = null) =>
            new(new EfSettingsStore(SettingsTestFactory.Audited(_database), baseline ?? SettingsBaseline.Default),
                Clock, actor, authorize ?? (_ => Task.FromResult(true)), _protector.Protect, _protector.Unprotect,
                (_, _) => Task.FromResult(Health));

        internal async Task AssertWritesAsync(long count)
        {
            Assert.Equal(count, (await Store.ReadAsync(Cancellation)).Revision);
            await using var db = _database.CreateContext();
            Assert.Equal(count, await db.AuditEvents.LongCountAsync(Cancellation));
        }

        public void Dispose() => _database.Dispose();
    }
}
