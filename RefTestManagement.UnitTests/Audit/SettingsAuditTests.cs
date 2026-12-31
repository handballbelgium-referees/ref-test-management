using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsAuditTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EachSuccessfulBatchRecordsOneStaffEventWithOnlySafeDifferences()
    {
        using var database = SqliteTestDatabase.Create();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-editor")], "test"))
            }
        };
        var audit = new AuditSaveChangesInterceptor(accessor, new AuditLogOptions());
        var defaults = SettingsBaseline.Default;
        var baseline = defaults with
        {
            Values = defaults.Values with { DelayMinutes = 20, BatchSize = 10 },
            Statuses = defaults.Statuses.Add("test-status", "synthetic-marker")
        };
        var store = new EfSettingsStore(new SettingsTestFactory(() => database.CreateContext(audit)), baseline);
        var start = DateTime.UtcNow;
        SettingsChange[] changes =
        [
            new(SettingId.ScheduledDelayMinutes, new(Number: 0)),
            new(SettingId.BatchSize, new(Number: 25)),
            new(SettingId.FeatureDispatchReports, new(Flag: false))
        ];
        await store.CommitAsync(0, changes, Cancellation);
        await store.CommitAsync(1, [new(SettingId.ScheduledDelayMinutes, null)], Cancellation);
        await using var db = database.CreateContext();
        var events = await db.AuditEvents.OrderBy(e => e.Version).ToArrayAsync(Cancellation);
        Assert.Equal(2, events.Length);
        Assert.All(events, entry =>
        {
            Assert.Equal("ApplicationSettingsChanged", entry.Type);
            Assert.Equal(ApplicationSettings.Stream.ToString(), entry.StreamId);
            Assert.Equal("test-editor", entry.ActorName);
            Assert.InRange(entry.Timestamp, start, DateTime.UtcNow);
            Assert.NotNull(entry.Data);
            Assert.DoesNotContain("synthetic-marker", entry.Data);
            Assert.DoesNotContain("payload", entry.Data, StringComparison.OrdinalIgnoreCase);
        });

        using var first = JsonDocument.Parse(events[0].Data!);
        Assert.Equal(1, first.RootElement.GetProperty("revision").GetInt64());
        var set = first.RootElement.GetProperty("changes").EnumerateArray()
            .ToDictionary(c => c.GetProperty("key").GetString()!);
        Assert.Equal(3, set.Count);
        CheckDifference(set["Features:DispatchReports"], "Set", "True", "False");
        CheckDifference(set["EmailConfiguration:ScheduledDelayMinutes"], "Set", "20", "0");
        CheckDifference(set["BackgroundJobConfiguration:BatchSize"], "Set", "10", "25");

        using var second = JsonDocument.Parse(events[1].Data!);
        Assert.Equal(2, second.RootElement.GetProperty("revision").GetInt64());
        var reset = Assert.Single(second.RootElement.GetProperty("changes").EnumerateArray());
        Assert.Equal("EmailConfiguration:ScheduledDelayMinutes", reset.GetProperty("key").GetString());
        CheckDifference(reset, "Reset", "0", "20");
    }

    [Fact]
    public async Task ReadPreviewRejectionReplayAndNoOpLeaveAuditAndRevisionUntouched()
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await using var db = database.CreateContext();
        SettingsChange[] changes = [new(SettingId.PassingPercentage, new(Number: 75))];
        var initial = await store.ReadAsync(Cancellation);
        _ = SettingsResolver.Apply(initial, changes);
        await store.CommitAsync(0, [new(SettingId.PassingPercentage, null)], Cancellation);
        Assert.False(await db.AuditEvents.AnyAsync(Cancellation));
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));

        await store.CommitAsync(0, changes, Cancellation);
        var replay = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            store.CommitAsync(0, changes, Cancellation));
        Assert.Equal("STALE", replay.Code);
        await Assert.ThrowsAsync<SettingsValidationException>(() => store.CommitAsync(1,
            [new(SettingId.PassingPercentage, null), new(SettingId.BatchSize, new(Number: 0))], Cancellation));
        var unchanged = await store.CommitAsync(1, changes, Cancellation);
        Assert.Equal(1, unchanged.Revision);
        Assert.Equal(75, unchanged.Values.Scoring.PassingPercentage);
        Assert.Equal(1, await db.AuditEvents.CountAsync(Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedAuditInsertRollsBackTheSettingsWrite(bool firstWrite)
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        if (!firstWrite)
            await store.CommitAsync(0, [new(SettingId.BatchSize, new(Number: 30))], Cancellation);
        var before = await store.ReadAsync(Cancellation);
        await using var db = database.CreateContext();
        // Make the database reject the actual INSERT, after the audit interceptor has staged the event.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_settings_audit BEFORE INSERT ON AuditEvents
            BEGIN SELECT RAISE(ABORT, 'test rejection'); END;
            """, Cancellation);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.CommitAsync(before.Revision,
            [new(SettingId.BatchSize, new(Number: 45)),
             new(SettingId.FeatureDispatchReports, new(Flag: false))], Cancellation));
        var after = await store.ReadAsync(Cancellation);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.Values.BatchSize, after.Values.BatchSize);
        Assert.Equal(before.LastReportPauseRevision, after.LastReportPauseRevision);
        Assert.True(after.Values.Features[SettingId.FeatureDispatchReports]);
        Assert.Equal(before.Revision, await db.AuditEvents.LongCountAsync(Cancellation));
    }

    private static void CheckDifference(JsonElement change, string action, string previous, string current)
    {
        Assert.Equal(new[] { "action", "current", "key", "previous" },
            change.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(action, change.GetProperty("action").GetString());
        Assert.Equal(previous, change.GetProperty("previous").GetString());
        Assert.Equal(current, change.GetProperty("current").GetString());
    }
}
