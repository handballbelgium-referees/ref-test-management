using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringPersistenceTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ScoringPolicy Policy = new(new(75, 1, 0, -1, true, true), ScoringOrigin.Override, Now, 1);

    [Fact]
    public async Task ReschedulingAndReloadPreserveTheOriginalPolicy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);
        var title = RefTestTitle.Create("Scoring");
        var settings = new ExamSessionSettings(1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null);
        var old = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("ScoringPolicy", old);
        Assert.Null(JsonSerializer.Deserialize<ExamSessionSettings>(old)!.ScoringPolicy);
        var session = ExamSession.Create(Guid.NewGuid(), "Scoring", title.Id, settings, Now);
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"], false, false, now: Now);
        session.AdoptScoringPolicy(Policy);
        attempt.AdoptScoringPolicy(Policy);
        var window = new RefTestSchedule(InvitationMode.Disabled, null, Now, Now.AddDays(1), "UTC");
        session.ReplaceSchedule(window);
        attempt.ReplaceSchedule(window);
        db.AddRange(title, attempt, session);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var loaded = await db.RefTests.SingleAsync(ct);
        var sitting = await db.ExamSessions.SingleAsync(ct);
        Assert.Equal(Policy, loaded.ScoringPolicy);
        Assert.Equal(Policy, sitting.Settings.ScoringPolicy);
        Assert.Equal(window, sitting.Settings.Schedule);
        Assert.Equal(window, loaded.Schedule);
        Assert.Null(loaded.Passed);
        Assert.Null(loaded.CompletionId);
        Assert.Throws<InvalidOperationException>(() => loaded.AdoptScoringPolicy(Policy));
        Assert.Throws<InvalidOperationException>(() => sitting.AdoptScoringPolicy(Policy));
    }

    [Fact]
    public void FuturePolicyFormatsCannotFallBackToDefaults()
    {
        var payload = JsonSerializer.Serialize(new { Policy.Rules, Policy.Origin, Policy.FrozenAtUtc, Version = 2 });
        Assert.Throws<ArgumentException>(() => JsonSerializer.Deserialize<ScoringPolicy>(payload));
    }
}
