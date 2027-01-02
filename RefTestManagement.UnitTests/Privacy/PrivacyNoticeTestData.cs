using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Independent synthetic sources for the four public documents. Never read deployment settings or locale files.</summary>
internal static class PrivacyNoticeTestData
{
    internal static PrivacyConfiguration Settings(DateOnly date, string version = "v1",
        string contact = "notice@example.invalid", int retention = 2) => new()
    {
        ControllerName = "Synthetic controller",
        ControllerAddress = "Synthetic address",
        ContactEmail = contact,
        RetentionYears = retention,
        NoticeVersion = version,
        NoticeEffectiveDate = date
    };

    internal static Dictionary<string, string> Locales() =>
        new[] { "en", "nl", "fr", "de" }.ToDictionary(language => language, language =>
            JsonSerializer.Serialize(new
            {
                ref_test = new { privacy_consent = $"{language} confirm", privacy_consent_link = $"{language} notice" },
                footer = new { privacy = $"{language} footer", cookies = $"{language} cookies" },
                cookies = new { title = "Cookies", intro = "Cookie summary" },
                privacy = new
                {
                    title = $"{language} test notice",
                    updated = "Effective {{effectiveDate}} version {{noticeVersion}}",
                    assistance = new { guidance = "Help", contact = "Contact" },
                    controller = new
                    {
                        title = "Controller",
                        body = "{{controllerName}} at {{controllerAddress}} via {{contactEmail}}"
                    },
                    data = new { title = "Data", body = "Recorded information" },
                    participantGroups = new
                    {
                        title = "Groups", purpose = "Group purpose", retention = "Group lifetime",
                        corrections = "Group corrections"
                    },
                    purposes = new { title = "Purposes", body = "Test purpose" },
                    basis = new { title = "Basis", body = "Test basis" },
                    recipients = new { title = "Recipients", body = "Test recipients use {{identityProvider}}" },
                    retention = new { title = "Retention", body = "For {{retentionYears}} years" },
                    rights = new { title = "Rights", body = "Write to {{contactEmail}}" },
                    dataExport = new { title = "Export", description = "Access", requestLink = "Request copy" },
                    consentWithdrawal = new { title = "Withdrawal", description = "Withdraw", requestLink = "Request withdrawal" }
                }
            }), StringComparer.Ordinal);

    internal static PrivacyNoticePublication Create(DateOnly date, string version = "v1") =>
        PrivacyNoticePublication.Create(Settings(date, version), Locales(), "Auth0");

    internal static Task<PrivacyNoticeEdition> PublishAsync(RefTestManagementContext db, DateTime now, string version = "v1")
    {
        var publication = Create(DateOnly.FromDateTime(BrusselsTime.ToLocal(now).Date), version);
        return PrivacyNoticeArchive.PublishAsync(db, publication, publication.Digest,
            TestContext.Current.CancellationToken, new Clock(now));
    }

    internal static async Task<PrivacyNoticeEdition> EnsurePublishedAsync(RefTestManagementContext db, DateTime now)
    {
        var ct = TestContext.Current.CancellationToken;
        if (!await db.PrivacyNoticeEditions.AnyAsync(ct))
            return await PublishAsync(db, now);
        return (await PrivacyNoticeEvidenceStore.CurrentAsync(db, new Clock(now), ct)).Current;
    }

    /// <summary>Confirm on a persisted pending attempt through the same versioned evidence save as the API.</summary>
    internal static async Task<Guid> ConfirmAsync(RefTestManagementContext db, RefTest attempt, DateTime now,
        string language = "en")
    {
        var ct = TestContext.Current.CancellationToken;
        var edition = await EnsurePublishedAsync(db, now);
        // The isolated publisher clears tracking when it creates the first edition.
        if (db.Entry(attempt).State == EntityState.Detached)
            db.Entry(attempt).State = EntityState.Unchanged;
        var choice = new PrivacyNoticeChoice(attempt.Id, attempt.Version, edition.Id, edition.NoticeVersion, language);
        var receipt = await PrivacyNoticeEvidenceStore.StageAsync(db, attempt, choice, new Clock(now), ct);
        await db.SaveChangesAsync(ct);
        return Assert.IsType<Guid>(receipt);
    }

    /// <summary>Submit exactly the public offer and participant ID returned by this host.</summary>
    internal static async Task<object> OfferedChoiceAsync(HttpClient client, string token, string language = "en")
    {
        const string query = """
            query($token: String!, $language: String!) {
              privacyNotice(language: $language) { noticeVersion revision document { language } }
              refTestByToken(token: $token) { ... on ParticipantRefTest { id noticeOfferRevision } }
            }
            """;
        using var result = await AuthorizationSchemaTests.ExecuteGraphQlWithVariablesAsync(client, query,
            new { token, language }, TestContext.Current.CancellationToken);
        Assert.Empty(AuthorizationSchemaTests.GraphQlErrors(result));
        var data = result.RootElement.GetProperty("data");
        var offer = data.GetProperty("privacyNotice");
        var participant = data.GetProperty("refTestByToken");
        return new
        {
            token,
            noticeVersion = offer.GetProperty("noticeVersion").GetString(),
            noticeRevision = offer.GetProperty("revision").GetString(),
            noticeLanguage = offer.GetProperty("document").GetProperty("language").GetString(),
            expectedAttemptId = participant.GetProperty("id").GetString(),
            noticeOfferRevision = participant.GetProperty("noticeOfferRevision").GetString()
        };
    }

    internal sealed class Clock(DateTime now) : TimeProvider
    {
        internal DateTime NowUtc { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(NowUtc, DateTimeKind.Utc));
    }
}
