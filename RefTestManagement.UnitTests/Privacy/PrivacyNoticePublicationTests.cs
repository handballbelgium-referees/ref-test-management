using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using static Handball.Belgium.RefTestManagement.UnitTests.PrivacyNoticeTestData;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticePublicationTests
{
    private static readonly DateOnly First = new(2028, 1, 5);
    private static readonly DateTime Now = new(2028, 1, 5, 10, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ReviewCoversEveryLanguageAndPublicValueIndependentlyOfFileOrder()
    {
        var source = Locales();
        var settings = Settings(First, "V1");
        var original = PrivacyNoticePublication.Create(settings, source, "Auth0");
        Assert.Equal("v1", original.NoticeVersion);
        Assert.Equal(4, original.Translations.Length);
        Assert.All(original.Translations, translation =>
            Assert.Equal($"{translation.Language} notice", translation.LinkLabel));
        Assert.DoesNotContain("{{", original.Document);
        Assert.Contains(settings.ContactEmail, original.Document);
        var reordered = source.Reverse().ToDictionary(p => p.Key, p => "  " + p.Value);
        Assert.Equal(original.Digest, PrivacyNoticePublication.Create(settings, reordered, "Auth0").Digest);

        foreach (var language in source.Keys)
        {
            var changed = new Dictionary<string, string>(source);
            changed.Remove(language);
            Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Create(settings, changed, "Auth0"));
            changed[language] = source[language].Replace("test notice", "updated notice", StringComparison.Ordinal);
            Assert.NotEqual(original.Digest, PrivacyNoticePublication.Create(settings, changed, "Auth0").Digest);
        }

        Assert.NotEqual(original.Digest, PrivacyNoticePublication.Create(
            Settings(First, contact: "new@example.invalid"), source, "Auth0").Digest);
        Assert.NotEqual(original.Digest, PrivacyNoticePublication.Create(Settings(First, retention: 1), source, "Auth0").Digest);
        Assert.NotEqual(original.Digest, Create(First.AddDays(1)).Digest);
        Assert.NotEqual(original.Digest, Create(First, "v2").Digest);
        Assert.Throws<ArgumentException>(() => Create(default));
        Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Create(Settings(First, retention: 9), source, "Auth0"));
        Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Create(Settings(First, contact: "invalid"), source, "Auth0"));
    }

    private static IConfiguration PublicationConfiguration(string? provider)
    {
        var settings = Settings(First);
        var values = new Dictionary<string, string?>
        {
            ["PrivacyConfiguration:ControllerName"] = settings.ControllerName,
            ["PrivacyConfiguration:ControllerAddress"] = settings.ControllerAddress,
            ["PrivacyConfiguration:ContactEmail"] = settings.ContactEmail,
            ["PrivacyConfiguration:NoticeVersion"] = settings.NoticeVersion,
            ["PrivacyConfiguration:NoticeEffectiveDate"] = First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["PrivacyConfiguration:RetentionYears"] = settings.RetentionYears.ToString(CultureInfo.InvariantCulture)
        };
        if (provider is not null) values["Identity:Provider"] = provider;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData(null, "Auth0")]
    [InlineData("  ", "Auth0")]
    [InlineData("Auth0", "Auth0")]
    [InlineData("Keycloak", "Keycloak")]
    [InlineData("  kEyClOaK  ", "Keycloak")]
    public void CommandRendersTheConfiguredSignInProviderInEveryLanguage(string? configured, string expected)
    {
        var configuration = PublicationConfiguration(configured);
        var candidate = PrivacyNoticePublicationCommand.CreateCandidate(configuration, Locales());

        Assert.Equal(expected, ConfigurationQueries.GetIdentityProvider(configuration));
        Assert.DoesNotContain("{{", candidate.Document);
        Assert.Equal(4, candidate.Translations.Length);
        Assert.All(candidate.Translations, translation =>
        {
            var recipients = Assert.Single(translation.Sections, section => section.Key == "recipients");
            Assert.Equal($"Test recipients use {expected}", Assert.Single(recipients.Paragraphs));
        });
    }

    [Fact]
    public void CommandRejectsAnUnsupportedProviderBeforePublication() =>
        Assert.Throws<InvalidOperationException>(() =>
            PrivacyNoticePublicationCommand.CreateCandidate(PublicationConfiguration("unsupported"), Locales()));

    [Fact]
    public async Task ChangingOnlyTheStaffProviderRequiresANewReviewInAllFourLanguages()
    {
        var source = Locales();
        var reviewed = PrivacyNoticePublicationCommand.CreateCandidate(PublicationConfiguration("Auth0"), source);
        var changed = PrivacyNoticePublicationCommand.CreateCandidate(PublicationConfiguration("Keycloak"), source);
        Assert.NotEqual(reviewed.Digest, changed.Digest);

        await using var database = await TemplateDatabase.OpenAsync(Ct);
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrivacyNoticeArchive.PublishAsync(db, changed, reviewed.Digest, Ct, new Clock(Now)));
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(Ct));
        Assert.False(await db.AuditEvents.AnyAsync(Ct));
    }

    [Fact]
    public void EarlierFormatOneDocumentsRetainTheirOriginalRecipientDisclosure()
    {
        var sample = Create(First);
        var legacy = sample.Document.Replace("Test recipients use Auth0", "Test recipients", StringComparison.Ordinal);
        Assert.NotEqual(sample.Document, legacy);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacy)));
        var edition = PrivacyNoticeEdition.Publish(sample.NoticeVersion, First, sample.EffectiveAtUtc, legacy, digest, Now);
        Assert.Equal(legacy, PrivacyNoticePublication.Read(edition).Document);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("https://example.invalid/")]
    public void OnlyCanonicalProviderNamesCanEnterTheDocument(string provider) =>
        Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Create(Settings(First), Locales(), provider));

    [Theory]
    [InlineData("\"privacy_consent\"", "\"missing\"")]
    [InlineData("\"privacy_consent_link\"", "\"missing\"")]
    [InlineData("\"privacy_consent\"", "\"privacy_consent\":\"duplicate\",\"privacy_consent\"")]
    [InlineData("{{controllerName}}", "{{other}}")]
    [InlineData("{{retentionYears}}", "")]
    [InlineData("{{noticeVersion}}", "{{noticeVersion}} {{noticeVersion}}")]
    [InlineData("{{identityProvider}}", "")]
    [InlineData("{{identityProvider}}", "{{identityProvider}} {{identityProvider}}")]
    [InlineData("{{identityProvider}}", "{{other}}")]
    [InlineData("{{identityProvider}}", "Keycloak or {{identityProvider}}")]
    [InlineData("{{identityProvider}}", "auth0 and {{identityProvider}}")]
    [InlineData("Test basis", "<b>Test</b>")]
    [InlineData("Test recipients", "https://example.invalid/")]
    [InlineData("\"fr test notice\"", "true")]
    [InlineData("\"fr test notice\"", "{")]
    public void OneInvalidTranslationPreventsPublicationReview(string original, string replacement)
    {
        var source = Locales();
        Assert.Contains(original, source["fr"]);
        source["fr"] = source["fr"].Replace(original, replacement, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Create(Settings(First), source, "Auth0"));
    }

    [Theory]
    [InlineData(2, 1, 23, 24)]
    [InlineData(7, 1, 22, 24)]
    [InlineData(3, 26, 23, 23)]
    [InlineData(10, 29, 22, 25)]
    public async Task HostsAgreeAtBrusselsMidnightAndNeverServeAFutureEdition(
        int month, int day, int previousDayUtcHour, int hoursToNextMidnight)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var first = await PublishAsync(db, Now);
        var candidate = Create(new DateOnly(2028, month, day), "v2");
        var boundary = new DateTime(2028, month, day, previousDayUtcHour, 0, 0, DateTimeKind.Utc).AddDays(-1);
        Assert.Equal(boundary, candidate.EffectiveAtUtc);
        var next = await PrivacyNoticeArchive.PublishAsync(db, candidate, candidate.Digest, Ct, clock);
        await using var other = await database.Factory().CreateDbContextAsync(Ct);
        clock.NowUtc = boundary.AddTicks(-1);
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(other, next.Id, Ct, clock));
        var before = Assert.IsType<PrivacyNoticeRead>(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        Assert.Equal(first.Id, before.Current.Id);
        Assert.Equal(boundary, before.RefreshAtUtc);
        clock.NowUtc = boundary;
        foreach (var host in new[] { db, other })
        {
            var active = Assert.IsType<PrivacyNoticeRead>(await PrivacyNoticeArchive.LoadAsync(host, null, Ct, clock));
            Assert.Equal(next.Id, active.Current.Id);
            Assert.Equal(candidate.Document, active.Content.Document);
            Assert.Equal(boundary.AddHours(hoursToNextMidnight), active.RefreshAtUtc);
        }
        clock.NowUtc = boundary.AddTicks(1);
        var old = Assert.IsType<PrivacyNoticeRead>(await PrivacyNoticeArchive.LoadAsync(other, first.Id, Ct, clock));
        Assert.Equal(first.Id, old.Edition.Id);
        Assert.Equal(first.Document, old.Content.Document);
        Assert.Equal(next.Id, old.Current.Id);
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(other, Guid.NewGuid(), Ct, clock));
    }

    [Fact]
    public async Task CorruptOrUnsupportedDuePublicationCannotFallBackToPreviousText()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var first = await PublishAsync(db, Now);
        var next = Create(First.AddDays(1), "v2");
        var staged = await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        db.ChangeTracker.Clear();
        var damaged = await db.PrivacyNoticeEditions.SingleAsync(e => e.Id == staged.Id, Ct);
        // Simulate an incompatible archive copied from a newer server, then a damaged supported row.
        var unsupported = next.Document.Replace("\"Format\":1", "\"Format\":2", StringComparison.Ordinal);
        Assert.NotEqual(next.Document, unsupported);
        db.Entry(damaged).Property(e => e.Document).CurrentValue = unsupported;
        await db.SaveChangesAsync(Ct);
        var previous = Assert.IsType<PrivacyNoticeRead>(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        Assert.Equal(first.Id, previous.Current.Id);
        clock.NowUtc = next.EffectiveAtUtc;
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, staged.Id, Ct, clock));
        db.Entry(damaged).Property(e => e.Document).CurrentValue = next.Document;
        db.Entry(damaged).Property(e => e.Digest).CurrentValue = first.Digest;
        await db.SaveChangesAsync(Ct);
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        Assert.Throws<ArgumentException>(() => PrivacyNoticePublication.Read(damaged));

        // A broken UTC index value could otherwise hide the new edition for an extra hour.
        db.Entry(damaged).Property(e => e.Digest).CurrentValue = next.Digest;
        db.Entry(damaged).Property(e => e.EffectiveAtUtc).CurrentValue = next.EffectiveAtUtc.AddHours(1);
        await db.SaveChangesAsync(Ct);
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, first.Id, Ct, clock));
    }

    [Fact]
    public async Task PublicationUsesThePrimaryUtcClockWithoutAClockOverride()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var before = DateTime.UtcNow.AddMinutes(-1);
        var candidate = Create(DateOnly.FromDateTime(before).AddDays(-1));
        var edition = await PrivacyNoticeArchive.PublishAsync(db, candidate, candidate.Digest, Ct);
        var loaded = Assert.IsType<PrivacyNoticeRead>(await PrivacyNoticeArchive.LoadAsync(db, null, Ct));
        Assert.Equal(edition.Id, loaded.Current.Id);
        Assert.Equal(DateTimeKind.Utc, loaded.NowUtc.Kind);
        Assert.InRange(loaded.NowUtc, before, DateTime.UtcNow.AddMinutes(1));
        Assert.True(loaded.RefreshAtUtc > loaded.NowUtc);
    }

    [Fact]
    public async Task OnlyAnExactReviewedReplayCanReuseAnEditionAfterRestart()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var candidate = Create(First);
        Assert.Null(await PrivacyNoticeArchive.LoadAsync(db, null, Ct, clock));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrivacyNoticeArchive.PublishAsync(db, candidate, Create(First, "other").Digest, Ct, clock));
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(Ct));
        await using var original = await Audited(database).CreateDbContextAsync(Ct);
        var first = await PrivacyNoticeArchive.PublishAsync(original, candidate, candidate.Digest, Ct, clock);

        var title = RefTestTitle.Create("Fixture");
        var attempt = RefTest.Create(title.Id, "Synthetic", "Exam", "exam@example.invalid",
            1, 15, ["q1"], false, false, now: Now);
        attempt.AcceptPrivacyNotice(first.NoticeVersion, Now);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        await using var restart = await Audited(database).CreateDbContextAsync(Ct);
        var replay = await PrivacyNoticeArchive.PublishAsync(restart, candidate, candidate.Digest, Ct, clock);
        Assert.Equal(first.Id, replay.Id);
        Assert.Single(await db.AuditEvents.ToListAsync(Ct));

        async Task RejectAsync(PrivacyNoticePublication changed) =>
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PrivacyNoticeArchive.PublishAsync(restart, changed, changed.Digest, Ct, clock));

        var source = Locales();
        source["de"] = source["de"].Replace("Test basis", "Revised basis", StringComparison.Ordinal);
        await RejectAsync(PrivacyNoticePublication.Create(Settings(First), source, "Auth0"));
        await RejectAsync(PrivacyNoticePublication.Create(Settings(First, retention: 3), Locales(), "Auth0"));
        await RejectAsync(PrivacyNoticePublication.Create(Settings(First, contact: "new@example.invalid"), Locales(), "Auth0"));
        await RejectAsync(Create(First, "other"));
        await RejectAsync(Create(First.AddDays(-1), "prior"));
        await RejectAsync(Create(First.AddDays(1), "V1"));
        var staged = Create(First.AddDays(5), "v2");
        await PrivacyNoticeArchive.PublishAsync(restart, staged, staged.Digest, Ct, clock);
        await RejectAsync(Create(First.AddDays(2), "intervening"));
        Assert.Equal(2, await db.PrivacyNoticeEditions.CountAsync(Ct));
        Assert.Equal(2, await db.AuditEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task LegacyVersionsCannotBeReusedForAnUnrelatedArchive()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var title = RefTestTitle.Create("Fixture");
        var legacy = RefTest.Create(title.Id, "Synthetic", "Exam", "exam@example.invalid",
            1, 15, ["q1"], false, false, now: Now);
        legacy.AcceptPrivacyNotice("V1", Now);
        db.AddRange(title, legacy);
        await db.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(db, Now));
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(Ct));
    }

    [Fact]
    public async Task CompetingPublicationsAtOneBoundaryCommitExactlyOneDocumentAndAudit()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        PrivacyNoticeMigrationTests.AssertProvider(database.Db);
        await using var first = await Audited(database).CreateDbContextAsync(Ct);
        await using var second = await Audited(database).CreateDbContextAsync(Ct);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Guid?> CompeteAsync(RefTestManagementContext writer, string version)
        {
            await ready.Task.WaitAsync(Ct);
            try
            {
                return (await PublishAsync(writer, Now, version)).Id;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        var a = CompeteAsync(first, "one");
        var b = CompeteAsync(second, "two");
        ready.SetResult();
        var winner = Assert.Single((await Task.WhenAll(a, b)).OfType<Guid>());
        var stored = await database.Db.PrivacyNoticeEditions.SingleAsync(Ct);
        Assert.Equal(winner, stored.Id);
        Assert.Equal(winner.ToString(), (await database.Db.AuditEvents.SingleAsync(Ct)).StreamId);
    }

    [Fact]
    public async Task InterruptedPublicationRollsBackBothDocumentAndAudit()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        PrivacyNoticeMigrationTests.AssertProvider(database.Db);
        await using var interrupted = await Audited(database, new FailAfterSave()).CreateDbContextAsync(Ct);
        await Assert.ThrowsAsync<Interrupted>(() => PublishAsync(interrupted, Now));
        Assert.False(await database.Db.PrivacyNoticeEditions.AnyAsync(Ct));
        Assert.False(await database.Db.AuditEvents.AnyAsync(Ct));
        await using var retry = await Audited(database).CreateDbContextAsync(Ct);
        var edition = await PublishAsync(retry, Now);
        Assert.Equal(edition.Id, (await database.Db.PrivacyNoticeEditions.SingleAsync(Ct)).Id);
        Assert.Equal("PrivacyNoticePublished", (await database.Db.AuditEvents.SingleAsync(Ct)).Type);
    }

    private static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database,
        params IInterceptor[] extra) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()), .. extra]);

    private sealed class Interrupted : Exception { }

    private sealed class FailAfterSave : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(eventData.Context!.Database.CurrentTransaction);
            throw new Interrupted();
        }
    }
}
