using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.PrivacyNoticeTestData;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeAuditTests
{
    private static readonly DateTime Now = new(2028, 2, 1, 22, 56, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IDbContextFactory<RefTestManagementContext> Factory(TemplateDatabase database)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "SyntheticStaff"), new Claim(ClaimTypes.Email, "staff@example.invalid")], "fixture"));
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = user } };
        return database.Factory(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()));
    }

    private static async Task<(PrivacyNoticeChoice Choice, RefTest Attempt)> SetupAsync(RefTestManagementContext db)
    {
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var edition = await PublishAsync(db, Now);
        var title = RefTestTitle.Create("Fixture");
        var attempt = RefTest.Create(title.Id, "Synthetic", "Candidate", "candidate@example.invalid",
            1, 30, ["q1"], false, false, now: Now.AddMinutes(-1));
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        return (new(attempt.Id, attempt.Version, edition.Id, edition.NoticeVersion, "nl"), attempt);
    }

    [Fact]
    public async Task DuplicateAndLaterChoicesCannotChangeStartEvidenceOrLeakTheActor()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var (choice, _) = await SetupAsync(database.Db);
        var next = Create(new DateOnly(2028, 2, 2), "v2");
        var clock = new Clock(Now);
        var second = await PrivacyNoticeArchive.PublishAsync(database.Db, next, next.Digest, Ct, clock);
        await using var db = await Factory(database).CreateDbContextAsync(Ct);
        var attempt = await db.RefTests.SingleAsync(Ct);
        var id = await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, choice, clock, Ct);
        Assert.NotNull(id);
        await db.SaveChangesAsync(Ct);
        var version = attempt.Version;
        clock.NowUtc = Now.AddMinutes(1);
        Assert.Equal(id, await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, choice, clock, Ct));
        Assert.Equal(0, await db.SaveChangesAsync(Ct));
        Assert.Equal(version, attempt.Version);
        var proof = await PrivacyNoticeEvidenceStore.RequirePendingAsync(db, attempt, clock, Ct);
        proof.BindStart(clock.NowUtc);
        attempt.Start("v1", clock.NowUtc);
        await db.SaveChangesAsync(Ct);

        clock.NowUtc = next.EffectiveAtUtc;
        var acknowledgement = new PrivacyNoticeChoice(attempt.Id, attempt.Version, second.Id,
            "v2", "fr", NoticePurpose.Acknowledgement);
        var before = attempt.Version;
        Assert.Null(await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, acknowledgement, clock, Ct));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(before + 1, attempt.Version);
        Assert.Null(await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, acknowledgement, clock, Ct));
        Assert.Equal(0, await db.SaveChangesAsync(Ct));

        var stored = await db.RefTests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("v1", stored.PrivacyNoticeVersion);
        Assert.Equal(Now, stored.PrivacyNoticeAcceptedAt);
        Assert.Equal(Now.AddMinutes(1), stored.StartedAt);
        Assert.Equal(2, await db.RefTestNoticeEvidence.CountAsync(Ct));
        var events = await db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("RefTestPrivacyNotice"))
            .OrderBy(a => a.Version).ToArrayAsync(Ct);
        Assert.Equal(["RefTestPrivacyNoticeAccepted", "RefTestPrivacyNoticeAcknowledged"],
            events.Select(a => a.Type));
        foreach (var item in events)
        {
            Assert.Equal("Participant", item.ActorName);
            Assert.Equal(string.Empty, item.ActorEmail);
            using var json = JsonDocument.Parse(item.Data!);
            Assert.Equal(["language", "noticeVersion"], json.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.DoesNotContain("@", item.Headers);
            Assert.DoesNotContain(id.Value.ToString(), item.Data! + item.Headers);
        }

        attempt.SoftReset();
        await db.SaveChangesAsync(Ct);
        Assert.Equal(2, await db.RefTestNoticeEvidence.CountAsync(Ct));
        await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() =>
            PrivacyNoticeEvidenceStore.RequirePendingAsync(db, attempt, clock, Ct));
        await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() =>
            PrivacyNoticeEvidenceStore.StageAsync(db, attempt, acknowledgement with { Purpose = NoticePurpose.Confirmation }, clock, Ct));
    }

    [Fact]
    public async Task StaleSameTimestampChangePersistsNeitherEvidenceNorAudit()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var (choice, _) = await SetupAsync(database.Db);
        var factory = Factory(database);
        await using var db = await factory.CreateDbContextAsync(Ct);
        var attempt = await db.RefTests.SingleAsync(Ct);
        var clock = new Clock(Now);
        await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, choice, clock, Ct);
        await db.SaveChangesAsync(Ct);

        var newer = choice with { OfferedRevision = attempt.Version, Language = "de" };
        await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, newer, clock, Ct);
        Assert.True(db.Entry(attempt).Property(t => t.Version).IsModified);
        await using (var competitor = await factory.CreateDbContextAsync(Ct))
        {
            var other = await competitor.RefTests.SingleAsync(Ct);
            other.Expire(Now);
            await competitor.SaveChangesAsync(Ct);
        }
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        db.ChangeTracker.Clear();
        Assert.Equal("nl", (await db.RefTestNoticeEvidence.SingleAsync(Ct)).Language);
        Assert.Single(await db.AuditEvents.Where(e => e.Type == "RefTestPrivacyNoticeAccepted").ToArrayAsync(Ct));
        Assert.Equal(RefTestStatus.Expired, (await db.RefTests.SingleAsync(Ct)).Status);
    }
}
