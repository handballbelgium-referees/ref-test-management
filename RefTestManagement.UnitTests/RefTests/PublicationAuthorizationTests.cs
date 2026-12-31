using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the HTTP policies, live checks and persisted effects of each release action.</summary>
public sealed class PublicationAuthorizationTests
{
    [Fact]
    public void PublicationIsRegisteredIndependentlyOfConfigurationApprovalAndEmail()
    {
        Assert.Single(Permissions.All, name => name == PublishResults);
        Assert.False(PermissionMatcher.IsSatisfied(
            [Permissions.RefTests.Create, CreateExamSession, ConfigureScoring, ConfigurePublication, Approve, SendResults,
             ViewList, ViewDetail, ViewDetailQuestions, ViewExamSession], PublishResults));
        Assert.True(PermissionMatcher.IsSatisfied([PublishResults], PublishResults));
    }

    [Theory]
    [InlineData(false, "SCORE", false, All)]
    [InlineData(false, "BOTH", false, Permissions.Superadmin)]
    [InlineData(true, "SCORE", false, Permissions.Superadmin)]
    [InlineData(true, "SCORE", true, All)]
    [InlineData(true, "BOTH", false, All)]
    public async Task PreviewConfirmationAndReceiptReplayRequireEveryLiveGrant(
        bool session, string action, bool implicitReview, string wildcard)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var target = await SeedAsync(host, session, implicitReview);
        var releasesReview = implicitReview || action == "BOTH";
        var grants = new List<string> { PublishResults, ViewDetail };
        if (session)
            grants.AddRange([ViewList, ViewExamSession]);
        if (releasesReview)
            grants.Add(ViewDetailQuestions);

        await using var read = host.Fixture.CreateDbContext();
        var initialAuditCount = await read.AuditEvents.CountAsync(Cancellation);
        using var anonymous = await target.PreviewAsync(host.Client, action);
        AssertDenied(anonymous);
        using var unrelated = await target.PreviewAsync(host.Client, action,
            ViewList, ViewExamSession, ViewDetail, ViewDetailQuestions, ConfigurePublication, SendResults, Approve);
        AssertDenied(unrelated);

        using var preview = await target.PreviewAsync(host.Client, action, [.. grants]);
        var summary = Preview(preview);
        Assert.Equal(1, summary.GetProperty("eligible").GetInt32());
        Assert.Equal(1, summary.GetProperty("scores").GetInt32());
        Assert.Equal(releasesReview ? 1 : 0, summary.GetProperty("reviews").GetInt32());
        Assert.Equal(implicitReview, summary.GetProperty("implicitReview").GetBoolean());
        var fingerprint = summary.GetProperty("fingerprint").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(fingerprint));
        var requestId = Guid.NewGuid();

        foreach (var grant in grants)
        {
            var missing = grants.Where(g => g != grant).ToArray();
            using var incomplete = await target.PreviewAsync(host.Client, action, missing);
            AssertDenied(incomplete);
            using var rejected = await target.ConfirmAsync(host.Client, action, fingerprint, requestId, missing);
            AssertDenied(rejected);

            host.Revoked.Add(grant);
            using var stalePreview = await target.PreviewAsync(host.Client, action, wildcard);
            AssertDenied(stalePreview);
            using var revoked = await target.ConfirmAsync(host.Client, action, fingerprint, requestId, wildcard);
            AssertDenied(revoked);
            host.Revoked.Clear();
        }
        Assert.Equal(initialAuditCount, await read.AuditEvents.CountAsync(Cancellation));
        Assert.False(await read.PublicationReceipts.AnyAsync(Cancellation));
        Assert.False(await read.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.Null((await read.RefTests.AsNoTracking().SingleAsync(Cancellation)).ScorePublishedAtUtc);

        using var confirmed = await target.ConfirmAsync(host.Client, action, fingerprint, requestId, wildcard);
        var receipt = Confirmation(confirmed);
        Assert.False(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal(1, receipt.GetProperty("scoresReleased").GetInt32());
        Assert.Equal(releasesReview ? 1 : 0, receipt.GetProperty("reviewsReleased").GetInt32());
        Assert.Equal(1, receipt.GetProperty("notifications").GetInt32());
        var saved = await read.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.NotNull(saved.ScorePublishedAtUtc);
        Assert.Equal(releasesReview, saved.ReviewPublishedAtUtc.HasValue);
        var events = await read.AuditEvents.CountAsync(Cancellation);
        Assert.True(events > initialAuditCount);

        // A stored receipt still requires live authorization for its original disclosures.
        foreach (var grant in grants)
        {
            host.Revoked.Add(grant);
            using var replayDenied = await target.ConfirmAsync(host.Client, action, fingerprint, requestId, [.. grants]);
            AssertDenied(replayDenied);
            host.Revoked.Clear();
        }
        using var replay = await target.ConfirmAsync(host.Client, action, fingerprint, requestId, [.. grants]);
        Assert.True(Confirmation(replay).GetProperty("replayed").GetBoolean());
        Assert.Equal(events, await read.AuditEvents.CountAsync(Cancellation));
        Assert.Single(await read.PublicationReceipts.ToListAsync(Cancellation));
        var delivery = await read.ResultDeliveryIntents.SingleAsync(Cancellation);
        Assert.Equal(releasesReview ? PublicationContent.FullReview : PublicationContent.Score, delivery.Content);
    }

    [Fact]
    public async Task ReviewActionRequiresQuestionDetailEvenAfterScorePublication()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var target = await SeedAsync(host, false);
        using var first = await target.PreviewAsync(host.Client, "SCORE", PublishResults, ViewDetail);
        using var released = await target.ConfirmAsync(host.Client, "SCORE",
            Preview(first).GetProperty("fingerprint").GetString()!, Guid.NewGuid(), PublishResults, ViewDetail);
        Assert.Equal(0, Confirmation(released).GetProperty("reviewsReleased").GetInt32());
        using var denied = await target.PreviewAsync(host.Client, "REVIEW", PublishResults, ViewDetail);
        AssertDenied(denied);

        using var preview = await target.PreviewAsync(host.Client, "REVIEW", PublishResults, ViewDetail, ViewDetailQuestions);
        var fingerprint = Preview(preview).GetProperty("fingerprint").GetString()!;
        var requestId = Guid.NewGuid();
        host.Revoked.Add(ViewDetailQuestions);
        using var blocked = await target.ConfirmAsync(host.Client, "REVIEW", fingerprint, requestId, All);
        AssertDenied(blocked);
        host.Revoked.Clear();
        using var result = await target.ConfirmAsync(host.Client, "REVIEW", fingerprint, requestId,
            PublishResults, ViewDetail, ViewDetailQuestions);
        var receipt = Confirmation(result);
        Assert.Equal(0, receipt.GetProperty("scoresReleased").GetInt32());
        Assert.Equal(1, receipt.GetProperty("reviewsReleased").GetInt32());
    }

    [Fact]
    public async Task StandalonePathCannotPublishASessionChild()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var group = await SeedAsync(host, true);
        var child = await StandaloneTargetAsync(host.Client);
        using var wrong = await child.PreviewAsync(host.Client, "BOTH", All);
        AssertDenied(wrong);
        using var valid = await group.PreviewAsync(host.Client, "BOTH", All);
        using var submit = await child.ConfirmAsync(host.Client, "BOTH",
            Preview(valid).GetProperty("fingerprint").GetString()!, Guid.NewGuid(), All);
        AssertDenied(submit);

        await using var db = host.Fixture.CreateDbContext();
        Assert.Null((await db.RefTests.SingleAsync(Cancellation)).ScorePublishedAtUtc);
        Assert.False(await db.PublicationReceipts.AnyAsync(Cancellation));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task UnavailableIdentityProviderDeniesEvenCachedSuperadmin()
    {
        using var fixture = new ExamSessionFixture();
        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var target = new Target(Guid.NewGuid().ToString(), true);
        using var preview = await target.PreviewAsync(client, "BOTH", Permissions.Superadmin);
        AssertDenied(preview);
        using var confirm = await target.ConfirmAsync(client, "BOTH", "unused", Guid.NewGuid(), Permissions.Superadmin);
        AssertDenied(confirm);
    }

    private static void AssertDenied(JsonDocument result)
    {
        Assert.Contains(GraphQlErrors(result), error =>
            error.GetProperty("extensions").GetProperty("code").GetString() is
                "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED" or "REFTEST_PUBLICATION_FORBIDDEN");
        Assert.DoesNotContain(Participant.Email, result.RootElement.GetRawText());
        Assert.DoesNotContain("\"fingerprint\":\"", result.RootElement.GetRawText());
    }

    private static JsonElement Preview(JsonDocument document)
    {
        Assert.Empty(GraphQlErrors(document));
        return document.RootElement.GetProperty("data").GetProperty("preview");
    }

    private static JsonElement Confirmation(JsonDocument document)
    {
        Assert.Empty(GraphQlErrors(document));
        return document.RootElement.GetProperty("data").GetProperty("confirm").GetProperty("publicationConfirmation");
    }

    private static async Task<Target> SeedAsync(ExamSessionMutationHost host, bool grouped, bool implicitReview = false)
    {
        var start = new DateTime(2031, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        var deadline = start.AddHours(1);
        host.Fixture.Now = deadline.AddMinutes(1);
        var title = RefTestTitle.Create("Publication");
        var scoring = new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, start, 1);
        var publication = new PublicationPolicy(new(PublicationMode.Manual,
            implicitReview ? PublicationMode.SessionClose : PublicationMode.Manual), grouped, PublicationOrigin.Override, start, 1);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, start, deadline, "UTC");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, true, now: start, schedule: schedule, scoringPolicy: scoring);
        await using var db = host.Fixture.CreateDbContext();
        db.AddRange(title, attempt);
        ExamSession? session = null;
        if (grouped)
        {
            var id = Guid.NewGuid();
            session = ExamSession.Create(id, "Sitting", title.Id, new ExamSessionSettings(
                1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], false, true, start,
                schedule, scoringPolicy: scoring, publicationPolicy: publication), start);
            var entry = session.AddEntry(id, Guid.NewGuid(), 1, start);
            entry.LinkAttempt(attempt, start);
            db.AddRange(session, entry, session.ConfirmSubmission(id, ExamSessionOperation.Create, [entry], start));
            session.LockRoster(start);
        }
        attempt.FreezePublication(publication);
        attempt.AcceptPrivacyNotice("v1", start);
        attempt.Start("v1", start);
        attempt.Complete(1, 1, 1, 100, [], [], [], now: start.AddMinutes(1));
        if (session is not null)
        {
            var window = SessionPublicationWindow.Calculate(deadline, [new(deadline, attempt.Status)]);
            db.SessionPublicationCycles.Add(session.ClosePublication(window, deadline));
        }
        await db.SaveChangesAsync(Cancellation);
        return session is null ? await StandaloneTargetAsync(host.Client) : new Target(session.Id.ToString(), true);
    }

    private static async Task<Target> StandaloneTargetAsync(HttpClient client)
    {
        using var list = await ExecuteGraphQlAsync(client, "{ refTests(first: 1) { nodes { id } } }", Cancellation, ViewList);
        Assert.Empty(GraphQlErrors(list));
        var node = list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")[0];
        return new Target(node.GetProperty("id").GetString()!, false);
    }

    private sealed record Target(string Id, bool Grouped)
    {
        internal Task<JsonDocument> PreviewAsync(HttpClient client, string action, params string[] grants)
        {
            var name = Grouped ? "previewExamSessionPublication" : "previewRefTestPublication";
            var idType = Grouped ? "UUID!" : "ID!";
            var query = $$"""
                query Preview($id: {{idType}}, $action: ReleaseAction!) {
                  preview: {{name}}(id: $id, action: $action) {
                    fingerprint eligible blocked excluded scores reviews implicitReview totalCount
                  }
                }
                """;
            return ExecuteGraphQlWithVariablesAsync(client, query, new { id = Id, action }, Cancellation, grants);
        }

        internal Task<JsonDocument> ConfirmAsync(HttpClient client, string action, string fingerprint,
            Guid requestId, params string[] grants)
        {
            var name = Grouped ? "publishExamSessionResults" : "publishRefTestResults";
            var type = Grouped ? "PublishExamSessionResultsInput" : "PublishRefTestResultsInput";
            var query = $$"""
                mutation Confirm($input: {{type}}!) {
                  confirm: {{name}}(input: $input) {
                    publicationConfirmation { scoresReleased reviewsReleased notifications replayed refreshFailed }
                  }
                }
                """;
            var input = new { id = Id, action, requestId, fingerprint };
            return ExecuteGraphQlWithVariablesAsync(client, query, new { input }, Cancellation, grants);
        }
    }
}
