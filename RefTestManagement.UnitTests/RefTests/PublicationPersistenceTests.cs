using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PublicationPersistenceTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LegacySettingsRoundTripWithoutInventingDecisionsAndKeepAdoptedValuesOnCopies()
    {
        await using var db = new Infrastructure.RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Ct);
        await db.Database.MigrateAsync(Ct);
        var title = RefTestTitle.Create("Publication");
        var settings = new ExamSessionSettings(1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null);
        var legacy = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("PublicationPolicy", legacy);
        var session = ExamSession.Create(Guid.NewGuid(), "Publication", title.Id,
            JsonSerializer.Deserialize<ExamSessionSettings>(legacy)!, Now);
        var adopted = RefTestPublicationDefaults.Adopt(true, false, Now);
        var deadline = Now.AddDays(1);
        session.AdoptPublication(adopted, deadline);
        session.AdoptScoringPolicy(new(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, Now, 1));
        session.ReplaceSchedule(new(InvitationMode.Disabled, null, Now, deadline, "UTC"));
        session.MarkAnswerKeyExposed();
        db.AddRange(title, session);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var stored = await db.ExamSessions.SingleAsync(Ct);
        Assert.Equal(adopted, stored.Settings.PublicationPolicy);
        Assert.True(stored.AnswerKeyExposed);
        Assert.Equal(1, stored.PublicationCycle);
        Assert.Equal(deadline, stored.NextPublicationCheckUtc);
        Assert.Equal(DateTimeKind.Utc, stored.NextPublicationCheckUtc!.Value.Kind);
        Assert.Throws<InvalidOperationException>(() => stored.AdoptPublication(adopted, deadline));
    }

    [Fact]
    public async Task PendingAndPublishedFactsStayBoundToTheSameGrade()
    {
        using var store = SqliteTestDatabase.Create();
        await using var db = store.CreateContext();
        var title = RefTestTitle.Create("Publication");
        var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 30, ["q"], false, false, now: Now);
        var policy = new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.Manual),
            false, PublicationOrigin.Override, Now, 1);
        attempt.FreezePublication(policy);
        attempt.AdoptScoringPolicy(new(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, Now, 1));
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        attempt.Complete(0, 0, 1, 0, [], ["q"], [], now: Now.AddMinutes(1));
        var key = attempt.CompletionId!.Value;
        Assert.Throws<InvalidOperationException>(() => attempt.ApplyPublication(new(Guid.NewGuid())));
        var held = new PublicationState(key);
        attempt.ApplyPublication(held);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var loaded = await db.RefTests.SingleAsync(Ct);
        Assert.Equal(held, loaded.PublicationState);
        var stamp = new PublicationStamp(Now.AddMinutes(2).AddTicks(1), PublicationTrigger.Manual, null);
        var both = new PublicationState(key, stamp, stamp);
        loaded.ApplyPublication(both);
        Assert.Throws<InvalidOperationException>(() => loaded.ApplyPublication(held));
        Assert.Throws<InvalidOperationException>(() => loaded.ApplyPublication(both with { Review = stamp with { AtUtc = stamp.AtUtc.AddTicks(1) } }));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Equal(both, (await db.RefTests.SingleAsync(Ct)).PublicationState);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.RefTests
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ScorePublishedAtUtc, (DateTime?)null), Ct));
    }

    [Fact]
    public async Task UniqueLedgerEntriesProtectRetriesAndKeepExplicitResendsIndependent()
    {
        using var store = SqliteTestDatabase.Create();
        await using var db = store.CreateContext();
        var title = RefTestTitle.Create("Ledger");
        var session = ExamSession.Create(Guid.NewGuid(), "Ledger", title.Id,
            new ExamSessionSettings(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), Now);
        var test = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 20, ["q"], false, false, now: Now);
        db.AddRange(title, session, test);
        var attempt = test.Id;
        var key = Guid.NewGuid();
        var request = Guid.NewGuid();
        var actor = new string('A', 64);
        var intent = new string('B', 64);
        ResultDeliveryIntent Delivery(Guid? id = null) => new(attempt, key, PublicationContent.Score, Now, Now, id);
        PublicationReceipt Receipt() => new(request, actor, intent, 1, 0, 1, Now);
        var cycle = new SessionPublicationCycle(session.Id, 1, Now);
        db.AddRange(Delivery(), Delivery(Guid.NewGuid()), Delivery(Guid.NewGuid()), Receipt(), cycle);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Equal(3, await db.ResultDeliveryIntents.CountAsync(Ct));
        var saved = await db.PublicationReceipts.SingleAsync(Ct);
        Assert.True(saved.Matches(actor, intent));
        Assert.False(saved.Matches(actor, actor));
        foreach (var duplicate in new object[] { Delivery(), Receipt(), new SessionPublicationCycle(session.Id, 1, Now) })
        {
            db.ChangeTracker.Clear();
            db.Add(duplicate);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }
}
