using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeEvidenceTests
{
    private static readonly DateOnly Effective = new(2028, 2, 29);
    private static readonly DateTime Boundary = new(2028, 2, 28, 23, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Accepted = Boundary.AddHours(15).AddTicks(37);

    [Theory]
    [InlineData("")]
    [InlineData(" x")]
    [InlineData("notice/v1")]
    [InlineData("révision")]
    [InlineData("123456789012345678901234567890123")]
    public void ArchiveRejectsAmbiguousOrUnrepresentableVersions(string version) =>
        Assert.Throws<ArgumentException>(() => Edition(version));

    [Fact]
    public void OnlyAnUnboundConfirmationCanBecomeFirstStartProof()
    {
        var id = Guid.NewGuid();
        var edition = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => Record(id, edition, "es"));
        Assert.Throws<ArgumentException>(() => Record(id, edition, "en", 0));
        Assert.Throws<ArgumentException>(() => Record(id, edition, "en", purpose: (NoticePurpose)0));
        var acknowledgement = Record(id, edition, "de", purpose: NoticePurpose.Acknowledgement);
        Assert.Throws<InvalidOperationException>(() => acknowledgement.BindStart(Accepted));
        var confirmation = Record(id, edition, "fr");
        Assert.Throws<InvalidOperationException>(() => confirmation.Anonymize());
        Assert.Throws<InvalidOperationException>(() => confirmation.BindStart(Accepted.AddTicks(-1)));
        Assert.Throws<InvalidOperationException>(() => confirmation.BindStart(DateTime.SpecifyKind(Accepted, DateTimeKind.Unspecified)));
        Assert.Null(confirmation.StartedAtUtc);
        confirmation.BindStart(Accepted);
        Assert.Throws<InvalidOperationException>(() => confirmation.BindStart(Accepted.AddMinutes(1)));
        var key = confirmation.ReplayKey;
        confirmation.Anonymize();
        Assert.Null(confirmation.OfferedRevision);
        Assert.NotEqual(key, confirmation.ReplayKey);
        Assert.Equal(Accepted, confirmation.StartedAtUtc);
        Assert.Equal(Accepted, confirmation.AcceptedAtUtc);
        Assert.Equal(edition, confirmation.EditionId);
        Assert.Equal("fr", confirmation.Language);
        Assert.Empty(confirmation.DomainEvents);
    }

    [Fact]
    public async Task ArchiveRoundTripsLargeMultilingualTextAndPublishesOnlyPublicIdentifiers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        await using var db = await database.Factory(new AuditSaveChangesInterceptor(
            new HttpContextAccessor(), new AuditLogOptions())).CreateDbContextAsync(ct);
        PrivacyNoticeMigrationTests.AssertProvider(db);
        // Exceed MySQL TEXT capacity even for a single language.
        var paragraph = new string('É', 90_000);
        var edition = Edition("Fixture_1-A.2", document:
            $$"""{"en":"{{paragraph}}","fr":"{{paragraph}}","nl":"{{paragraph}}","de":"{{paragraph}}"}""");
        db.Add(edition);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var stored = await db.PrivacyNoticeEditions.SingleAsync(ct);
        Assert.Equal(edition.Id, stored.Id);
        Assert.Equal("fixture_1-a.2", stored.NoticeVersion);
        Assert.Equal(Effective, stored.EffectiveDate);
        Assert.Equal(Boundary, stored.EffectiveAtUtc);
        Assert.Equal(DateTimeKind.Utc, stored.EffectiveAtUtc.Kind);
        Assert.Equal(edition.Document, stored.Document);
        Assert.Equal(edition.Digest, stored.Digest);
        var audit = await db.AuditEvents.SingleAsync(ct);
        Assert.Equal("PrivacyNoticePublished", audit.Type);
        Assert.Equal("System", audit.ActorName);
        Assert.Empty(audit.ActorEmail);
        using var data = JsonDocument.Parse(Assert.IsType<string>(audit.Data));
        Assert.Equal(["editionId", "effectiveDate", "noticeVersion"],
            data.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(edition.Id, data.RootElement.GetProperty("editionId").GetGuid());
        Assert.Equal(stored.NoticeVersion, data.RootElement.GetProperty("noticeVersion").GetString());
        Assert.Equal(Effective, data.RootElement.GetProperty("effectiveDate").Deserialize<DateOnly>());

        db.Add(Edition("FIXTURE_1-a.2", 1));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        db.ChangeTracker.Clear();
        db.Add(Edition("other"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        Assert.Equal(1, await db.PrivacyNoticeEditions.CountAsync(ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task OneChoiceWinsEachOfferWhileAcknowledgementsAreUniqueByEditionAndLanguage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var title = RefTestTitle.Create("Fixture");
        var attempt = Attempt(title.Id);
        var other = Attempt(title.Id);
        var first = Edition("v1");
        var second = Edition("v2", 1);
        var confirmation = Record(attempt.Id, first.Id, "fr");
        db.AddRange(title, attempt, other, first, second, confirmation,
            Record(other.Id, first.Id, "fr"),
            Record(attempt.Id, second.Id, "nl", 2),
            Record(attempt.Id, second.Id, "nl", 3, NoticePurpose.Acknowledgement),
            Record(attempt.Id, second.Id, "de", 4, NoticePurpose.Acknowledgement));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        async Task AssertRejectedAsync(RefTestNoticeEvidence candidate)
        {
            db.Add(candidate);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
        }

        await AssertRejectedAsync(Record(attempt.Id, first.Id, "fr"));
        await AssertRejectedAsync(Record(attempt.Id, second.Id, "en"));
        await AssertRejectedAsync(Record(attempt.Id, second.Id, "nl", 5, NoticePurpose.Acknowledgement));
        await AssertRejectedAsync(Record(Guid.NewGuid(), second.Id, "en"));
        await AssertRejectedAsync(Record(attempt.Id, Guid.NewGuid(), "fr", 6));
        Assert.Equal(5, await db.RefTestNoticeEvidence.CountAsync(ct));

        // The database enforces both deletion paths without any evidence tracked in this context.
        db.Remove(first);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        db.ChangeTracker.Clear();
        db.Remove(attempt);
        await db.SaveChangesAsync(ct);
        Assert.Equal(other.Id, (await db.RefTestNoticeEvidence.SingleAsync(ct)).RefTestId);
        Assert.Equal(2, await db.PrivacyNoticeEditions.CountAsync(ct));
    }

    [Fact]
    public async Task CompetingStartsCannotRebindTheWinningTimestampOrLosePrecision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var title = RefTestTitle.Create("Fixture");
        var attempt = Attempt(title.Id);
        var edition = Edition("v1");
        var confirmation = Record(attempt.Id, edition.Id, "en");
        db.AddRange(title, attempt, edition, confirmation);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        await using var stale = await database.Factory().CreateDbContextAsync(ct);
        var second = await stale.RefTestNoticeEvidence.SingleAsync(ct);
        var winner = await db.RefTestNoticeEvidence.SingleAsync(ct);
        var started = Accepted.AddTicks(45);
        winner.BindStart(started);
        await db.SaveChangesAsync(ct);
        second.BindStart(started.AddMinutes(1));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(ct));

        var proof = await db.RefTestNoticeEvidence.AsNoTracking().SingleAsync(ct);
        Assert.Equal(confirmation.Id, proof.Id);
        Assert.Equal(2, proof.Version);
        Assert.Equal(Accepted, proof.AcceptedAtUtc);
        Assert.Equal(DateTimeKind.Utc, proof.AcceptedAtUtc.Kind);
        Assert.Equal(started, proof.StartedAtUtc);
        Assert.Equal(DateTimeKind.Utc, proof.StartedAtUtc?.Kind);
    }

    private static PrivacyNoticeEdition Edition(string version, int offset = 0, string document = "{}") =>
        PrivacyNoticeEdition.Publish(version, Effective.AddDays(offset), Boundary.AddDays(offset), document,
            new string('A', 64), Boundary.AddDays(-1));

    private static RefTestNoticeEvidence Record(Guid attempt, Guid edition, string language,
        long revision = 1, NoticePurpose purpose = NoticePurpose.Confirmation) =>
        RefTestNoticeEvidence.Record(attempt, edition, language, purpose, revision, Accepted);

    private static RefTest Attempt(Guid title) =>
        RefTest.Create(title, "Synthetic", "Exam", "exam@example.invalid", 1, 15, ["q1"],
            false, false, now: Boundary);
}
