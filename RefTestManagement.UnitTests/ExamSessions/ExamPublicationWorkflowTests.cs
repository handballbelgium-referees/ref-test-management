using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using QuestPDF.Infrastructure;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using Grants = Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Drive the HTTP schema and worker passes against the same disposable SQLite store.</summary>
public sealed class ExamPublicationWorkflowTests : IAsyncLifetime, ILivePermissionVerifier
{
    private const string Fields = """
        availability scoreAvailability reviewAvailability percentage scoringOutcome passingPercentage
        selectedAnswerIds questions { id answers { id key: isCorrect } }
        """;
    private const string Receipt = "examSessionReceipt { sessionId accepted failed rows { entryId } }";
    private readonly ExamSessionFixture _clock = new() { Now = new(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly CapturedMail _mail = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _draw;
    private int _reviewReads;

    private async Task<(string Id, string Link)> CreateStandaloneAsync()
    {
        var created = await MutateAsync("createRefTests", new
        {
            title = new { name = "Practice" }, numberOfQuestions = 2, maxTimeInMinutes = 30,
            users = new[] { new { firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } },
            randomQuestionsForEachUser = false, sendAutomatedInvitations = true, sendAutomatedResults = true,
            expectedPublicationDefaults = new { score = "IMMEDIATE", review = "MANUAL", revision = 1 },
            publicationOverride = new { score = "MANUAL", review = "MANUAL" }
        }, "createRefTestsResult { successfullyCreated }", Grants.All);
        Assert.Equal(1, created.GetProperty("createRefTestsResult").GetProperty("successfullyCreated").GetInt32());
        var list = await CallAsync("{ result: refTests(first: 1) { nodes { id } } }", null, Grants.All);
        var id = list.GetProperty("nodes")[0].GetProperty("id").GetString()!;
        await using var db = _clock.CreateDbContext();
        return (id, Invitation(await db.RefTests.SingleAsync(Cancellation)));
    }

    [Fact]
    public async Task Standalone_manual_score_and_review_have_separate_messages_and_survive_session_expiry()
    {
        var (id, link) = await CreateStandaloneAsync();
        await using var db = _clock.CreateDbContext();
        var session = await StartAsync(link);
        AssertHeld(await FinishAsync(session, "wrong"));
        AssertHeld(await ReadAsync(link));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));

        await ReleaseAsync(id, "SCORE", grouped: false);
        AssertScoreOnly(await ReadAsync(session), -50);
        _clock.Now = _clock.Now.AddMinutes(5);
        await DrainResultsAsync(_app.Services);
        _mail.AssertDelivery(Participant.Email, -50, 0);
        AssertScoreOnly(await ReadAsync(link), -50);
        Assert.Equal(0, _reviewReads);

        _clock.Now = _clock.Now.AddDays(1);
        Assert.Equal("RefTestNotFoundError", (await ReadAsync(session)).GetProperty("__typename").GetString());
        await ReleaseAsync(id, "REVIEW", grouped: false);
        AssertReview(await ReadAsync(link), -50, "wrong");
        Assert.Equal(1, _mail.Count);
        _clock.Now = _clock.Now.AddMinutes(5);
        await DrainResultsAsync(_app.Services);
        _mail.AssertDelivery(Participant.Email, -50, 0, 4);
        Assert.Equal(2, _mail.Count);
        Assert.Equal(2, await db.PublicationReceipts.CountAsync(Cancellation));
        Assert.Equal(2, await db.ResultDeliveryIntents.CountAsync(i => i.Status == ResultDeliveryStatus.Accepted, Cancellation));
    }

    [Fact]
    public async Task Recipient_change_invalidates_preview_then_competing_staff_commit_only_one_delivery()
    {
        var (id, link) = await CreateStandaloneAsync();
        AssertHeld(await FinishAsync(await StartAsync(link), "wrong"));
        await using var db = _clock.CreateDbContext();
        var attempt = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        var target = new PublicationScope(attempt.Id, false, ReleaseAction.Score);
        // The HTTP test server always assigns the same subject. Give the competing request
        // its own authorized subject, scope and preview, sharing only the database and clock.
        await using var request = _app.Services.CreateAsyncScope();
        var services = request.ServiceProvider;
        var protector = _keys.CreateProtector("second-staff");
        var other = new PublishResultsHandler(services.GetRequiredService<IPublicationUnitOfWork>,
            services.GetRequiredService<EmailConfiguration>(), _clock, "second-staff",
            (_, _) => Task.FromResult(true), protector.Protect, protector.Unprotect, (_, _, _) => Task.CompletedTask);
        async Task AssertStaleAsync(PublicationPreview preview)
        {
            var error = await Assert.ThrowsAsync<PublicationCommandException>(() =>
                other.PublishAsync(target, Guid.NewGuid(), preview.Fingerprint, Cancellation));
            Assert.Equal("REFTEST_PUBLICATION_STALE", error.Code);
        }

        var original = await other.PreviewAsync(target, 1, 0, Cancellation);
        // Completed attempts cannot be edited in the UI. Simulate a versioned correction in storage.
        var corrected = $"{Guid.NewGuid():N}@example.invalid";
        await db.RefTests.Where(t => t.Id == attempt.Id).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Email, corrected).SetProperty(t => t.Version, t => t.Version + 1), Cancellation);
        await AssertStaleAsync(original);
        Assert.False(await db.PublicationReceipts.AnyAsync(Cancellation));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));

        var fresh = await other.PreviewAsync(target, 1, 0, Cancellation);
        _clock.BeforeSave = () => ReleaseAsync(id, "SCORE", grouped: false);
        await AssertStaleAsync(fresh);
        Assert.Null(_clock.BeforeSave);
        Assert.Single(await db.PublicationReceipts.ToListAsync(Cancellation));
        Assert.Single(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "RefTestPublished", Cancellation));
        _clock.Now = _clock.Now.AddMinutes(5);
        await DrainResultsAsync(_app.Services);
        Assert.Equal(1, _mail.Count);
        _mail.AssertDelivery(corrected, -50, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovered_entry_starting_at_the_last_second_keeps_the_key_held_through_an_extension(bool manualScore)
    {
        // Leave one failed row out of publication and recover the other with the original policy.
        var people = Enumerable.Range(0, 3).Select(_ => new
        {
            rowKey = Guid.NewGuid(), firstName = Participant.FirstName, lastName = Participant.LastName,
            email = $"{Guid.NewGuid():N}@example.invalid"
        }).ToArray();
        var created = await MutateAsync("createExamSession", new
        {
            requestId = Guid.NewGuid(), name = "Practice", title = new { name = "Practice" },
            selection = "RANDOM_PER_PARTICIPANT", numberOfQuestions = 2, maxTimeInMinutes = 30,
            rows = people,
            sendAutomatedInvitations = true, sendAutomatedResults = true,
            expectedPublicationDefaults = new { score = "IMMEDIATE", review = "SESSION_CLOSE", revision = 1 },
            publicationOverride = manualScore ? new { score = "MANUAL", review = "SESSION_CLOSE" } : null
        }, Receipt, Grants.Create, Grants.CreateExamSession, Grants.ConfigurePublication);
        var receipt = created.GetProperty("examSessionReceipt");
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(2, receipt.GetProperty("failed").GetInt32());
        var sessionId = receipt.GetProperty("sessionId").GetString()!;
        var entryId = receipt.GetProperty("rows")[1].GetProperty("entryId").GetString();
        _clock.Now = _clock.Now.AddHours(2);
        var retry = await MutateAsync("retryExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(),
            rows = new[] { new { entryId, expectedVersion = 1L, firstName = Participant.FirstName,
                lastName = Participant.LastName, email = people[1].email } }
        }, Receipt, Grants.Create, Grants.RetryExamSessionEntries, Grants.ViewList, Grants.ViewExamSession);
        Assert.Equal(1, retry.GetProperty("examSessionReceipt").GetProperty("accepted").GetInt32());
        var roster = await CallAsync("""
            query($id: UUID!) { result: examSession(id: $id) { roster(first: 3) { nodes { id refTestId } } } }
            """, new { id = sessionId }, Grants.All);
        var rows = roster.GetProperty("roster").GetProperty("nodes").EnumerateArray().Take(2).ToArray();
        var ids = rows.Select(r => r.GetProperty("refTestId").GetString()).ToArray();
        var approved = await MutateAsync("approveRefTests", new { ids }, "approveRefTestsResult { successfullyApproved }", Grants.All);
        Assert.Equal(2, approved.GetProperty("approveRefTestsResult").GetProperty("successfullyApproved").GetInt32());

        await using var db = _clock.CreateDbContext();
        var attempts = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
        var first = attempts[Guid.Parse(rows[0].GetProperty("id").GetString()!)];
        var late = attempts[Guid.Parse(entryId!)];
        var firstLink = Invitation(first);
        var lateLink = Invitation(late);
        var earlyResult = await FinishAsync(await StartAsync(firstLink), "wrong");
        if (manualScore) AssertHeld(earlyResult);
        else AssertScoreOnly(earlyResult, -50);

        var cutoff = new DateTimeOffset(late.StartBeforeUtc!.Value, TimeSpan.Zero);
        _clock.Now = cutoff.AddSeconds(-1);
        var last = await StartAsync(lateLink);
        var extension = await MutateAsync("extendRefTestTime", new { id = ids[1], additionalMinutes = 10 },
            "refTest { maxTimeInMinutes }", Grants.All);
        Assert.Equal(40, extension.GetProperty("refTest").GetProperty("maxTimeInMinutes").GetInt32());

        // The separate worker has no API request scope. A restarted sweep must see persisted decisions.
        await using var worker = CreateWorker();
        _clock.Now = cutoff.AddMinutes(35);
        await SweepAsync(worker);
        Assert.False(await db.SessionPublicationCycles.AnyAsync(Cancellation));
        await DrainResultsAsync(worker);
        if (manualScore) AssertHeld(await ReadAsync(firstLink));
        else AssertScoreOnly(await ReadAsync(firstLink), -50);
        Assert.Equal(0, _reviewReads);
        Assert.Equal(manualScore ? 0 : 1, _mail.Count);
        if (!manualScore) _mail.AssertDelivery(people[0].email, -50, 0);

        _clock.Now = cutoff.AddMinutes(40);
        var lateResult = await FinishAsync(last, "right", "wrong2");
        if (manualScore) AssertHeld(lateResult);
        else AssertScoreOnly(lateResult, 0);
        await SweepAsync(worker);
        await SweepAsync(worker);
        Assert.Single(await db.SessionPublicationCycles.ToListAsync(Cancellation));
        if (manualScore)
        {
            AssertHeld(await ReadAsync(firstLink));
            AssertHeld(await ReadAsync(lateLink));
            Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
            await ReleaseAsync(sessionId, "SCORE", grouped: true);
        }
        AssertReview(await ReadAsync(firstLink), -50, "wrong");
        AssertReview(await ReadAsync(lateLink), 0, "right", "wrong2");
        _clock.Now = _clock.Now.AddMinutes(5);
        await DrainResultsAsync(worker);
        Assert.Equal(manualScore ? 2 : 3, _mail.Count);
        _mail.AssertDelivery(people[0].email, -50, manualScore ? [4] : [0, 4]);
        _mail.AssertDelivery(people[1].email, 0, 4);
        Assert.Equal(2, await db.ResultDeliveryIntents.CountAsync(i => i.Content == PublicationContent.FullReview &&
            i.Status == ResultDeliveryStatus.Accepted, Cancellation));
        Assert.Equal(manualScore ? 0 : 1, await db.ResultDeliveryIntents.CountAsync(i =>
            i.Status == ResultDeliveryStatus.Superseded && i.RefTestId == late.Id, Cancellation));
    }

    [Fact]
    public async Task Original_invitation_keeps_the_historical_percentage_without_inventing_a_verdict_or_sending_mail()
    {
        await using var db = _clock.CreateDbContext();
        var title = RefTestTitle.Create("Archive");
        var start = _clock.Now.AddDays(-10).UtcDateTime;
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            2, 30, ["q1", "q2"], true, true, now: start);
        var link = attempt.GetIssuedToken();
        attempt.AcceptPrivacyNotice("v1", start);
        attempt.Start("v1", start);
        attempt.Complete(0, 0, 2, 0, [], ["q1", "q2"], [], now: start.AddMinutes(2));
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);

        await PublicationUpgrade.InitializeAsync(db, _clock.Now.UtcDateTime, Cancellation);
        await PublicationUpgrade.InitializeAsync(db, _clock.Now.AddHours(1).UtcDateTime, Cancellation);
        var view = await ReadAsync(link);
        AssertScoreOnly(view, 0);
        Assert.Equal("POLICY_UNKNOWN", view.GetProperty("scoringOutcome").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("passingPercentage").ValueKind);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "PublicationUpgrade", Cancellation));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.Equal(0, _reviewReads);
    }

    private async Task ReleaseAsync(string id, string action, bool grouped)
    {
        var scope = grouped ? "ExamSession" : "RefTest";
        var type = grouped ? "UUID" : "ID";
        var preview = await CallAsync($$"""
            query($id: {{type}}!, $action: ReleaseAction!) {
              result: preview{{scope}}Publication(id: $id, action: $action, first: 1) {
                eligible excluded fingerprint implicitReview rows { completed }
              }
            }
            """, new { id, action }, Grants.All);
        Assert.Single(preview.GetProperty("rows").EnumerateArray());
        var count = grouped ? 2 : 1;
        Assert.Equal(count, preview.GetProperty("eligible").GetInt32());
        Assert.Equal(grouped ? 1 : 0, preview.GetProperty("excluded").GetInt32());
        Assert.Equal(grouped, preview.GetProperty("implicitReview").GetBoolean());
        var input = new { id, action, requestId = Guid.NewGuid(), fingerprint = preview.GetProperty("fingerprint").GetString() };
        foreach (var replay in new[] { false, true })
        {
            var result = await MutateAsync($"publish{scope}Results", input,
                "publicationConfirmation { replayed scoresReleased reviewsReleased notifications }", Grants.All);
            var confirmation = result.GetProperty("publicationConfirmation");
            Assert.Equal(replay, confirmation.GetProperty("replayed").GetBoolean());
            Assert.Equal(action == "SCORE" ? count : 0, confirmation.GetProperty("scoresReleased").GetInt32());
            Assert.Equal(grouped || action == "REVIEW" ? count : 0, confirmation.GetProperty("reviewsReleased").GetInt32());
            Assert.Equal(count, confirmation.GetProperty("notifications").GetInt32());
        }
    }

    private static void AssertHeld(JsonElement view)
    {
        Assert.Equal("PENDING", view.GetProperty("scoreAvailability").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("percentage").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("scoringOutcome").ValueKind);
        AssertReviewHeld(view);
    }

    private static void AssertScoreOnly(JsonElement view, double percentage)
    {
        Assert.Equal("RELEASED", view.GetProperty("scoreAvailability").GetString());
        Assert.Equal(percentage, view.GetProperty("percentage").GetDouble());
        AssertReviewHeld(view);
    }

    private static void AssertReviewHeld(JsonElement view)
    {
        Assert.Equal("COMPLETED", view.GetProperty("availability").GetString());
        Assert.Equal("PENDING", view.GetProperty("reviewAvailability").GetString());
        Assert.Empty(view.GetProperty("questions").EnumerateArray());
        Assert.Empty(view.GetProperty("selectedAnswerIds").EnumerateArray());
    }

    private static void AssertReview(JsonElement view, double percentage, params string[] answers)
    {
        Assert.Equal("RELEASED", view.GetProperty("reviewAvailability").GetString());
        Assert.Equal(percentage, view.GetProperty("percentage").GetDouble());
        Assert.Equal(answers, view.GetProperty("selectedAnswerIds").EnumerateArray().Select(a => a.GetString()));
        var questions = view.GetProperty("questions");
        Assert.Equal(2, questions.GetArrayLength());
        foreach (var question in questions.EnumerateArray())
            foreach (var option in question.GetProperty("answers").EnumerateArray())
                Assert.Equal(option.GetProperty("id").GetString()!.StartsWith("right", StringComparison.Ordinal),
                    option.GetProperty("key").GetBoolean());
    }

    private string Invitation(RefTest attempt) =>
        _app.Services.GetRequiredService<IRefTestInvitationTokenProtection>().Unprotect(attempt.ProtectedInvitationToken!);

    private async Task<string> StartAsync(string link)
    {
        var consent = await MutateAsync("acceptPrivacyNotice", await PrivacyNoticeTestData.OfferedChoiceAsync(_client, link),
            "participantRefTest { id noticeReceiptId }");
        var noticeReceiptId = Guid.Parse(consent.GetProperty("participantRefTest").GetProperty("noticeReceiptId").GetString()!);
        var exchange = await MutateAsync("createRefTestSession", new { token = link }, "participantSessionDto { sessionToken }");
        var token = exchange.GetProperty("participantSessionDto").GetProperty("sessionToken").GetString()!;
        var start = await MutateAsync("startRefTest", new { token, noticeReceiptId }, "participantRefTest { availability }");
        Assert.Equal("RUNNING", start.GetProperty("participantRefTest").GetProperty("availability").GetString());
        return token;
    }

    private async Task<JsonElement> FinishAsync(string token, params string[] selectedAnswerIds) =>
        (await MutateAsync("completeRefTest", new { token, selectedAnswerIds, language = "en" },
            $"participantRefTest {{ {Fields} }}")).GetProperty("participantRefTest");

    private Task<JsonElement> ReadAsync(string token) => CallAsync($$"""
        query($token: String!) { result: refTestByToken(token: $token) { __typename ... on ParticipantRefTest { {{Fields}} } } }
        """, new { token });

    private Task<JsonElement> MutateAsync(string operation, object input, string fields, params string[] grants) =>
        CallAsync($$"""
            mutation($input: {{char.ToUpperInvariant(operation[0]) + operation[1..]}}Input!) {
              result: {{operation}}(input: $input) { {{fields}} }
            }
            """, new { input }, grants);

    private async Task<JsonElement> CallAsync(string query, object? variables, params string[] grants)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(_client, query, variables, Cancellation, grants);
        Assert.Empty(GraphQlErrors(result).Select(e => e.TryGetProperty("extensions", out var extensions) &&
            extensions.TryGetProperty("code", out var code) ? code.GetString() : "GraphQL execution error"));
        return result.RootElement.GetProperty("data").GetProperty("result").Clone();
    }

    private async Task DrainResultsAsync(IServiceProvider provider)
    {
        await using var db = _clock.CreateDbContext();
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, _clock);
        var ready = await queue.GetReadyJobIdsAsync(_clock.Now.UtcDateTime, 3, 100, Cancellation);
        var ids = await db.Jobs.Where(j => ready.Contains(j.Id) && j.JobType == JobType.ResultEmail)
            .Select(j => j.Id).ToListAsync(Cancellation);
        foreach (var id in ids)
        {
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IJobQueueStore>();
            var job = await store.ClaimJobAsync(id, 3, TimeSpan.FromMinutes(1), Cancellation);
            Assert.NotNull(job);
            await BackgroundJobService.ProcessJobAsync(job, scope.ServiceProvider, store, NullLogger.Instance, 3, Cancellation);
            Assert.Equal(JobStatus.Completed, job.Status);
        }
    }

    private static async Task SweepAsync(IServiceProvider provider)
    {
        using var service = ActivatorUtilities.CreateInstance<SessionPublicationService>(provider);
        await RunOnceAsync(service, Cancellation);
    }

    // Invoke one production pass without waiting on the hosted timer or racing SQLite connections.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RunOnceAsync")]
    private static extern Task RunOnceAsync(SessionPublicationService service, CancellationToken cancellationToken);

    private ServiceProvider CreateWorker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<RefTestManagementContext>>(_clock);
        Configure(services);
        return services.BuildServiceProvider();
    }

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
        CancellationToken cancellationToken = default) => Task.FromResult(true);

    public async ValueTask InitializeAsync()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        await using var db = _clock.CreateDbContext();
        await PrivacyNoticeTestData.EnsurePublishedAsync(db, _clock.Now.UtcDateTime);
        _app = await StartApiTestServerAsync(_clock, Configure);
        _client = _app.GetTestClient();
    }

    private void Configure(IServiceCollection services)
    {
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            switch (method)
            {
                case nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync):
                    return Task.FromResult(++_draw is 2 or 3 ? new List<string>() : ["q1", "q2"]);
                case nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync):
                    if ((bool)args[2]!) _reviewReads++;
                    return Task.FromResult(((IReadOnlyList<string>)args[0]!).Select(QuestionFor).ToList());
                case nameof(IIhfRulesQuestionsService.CalculateScoreAsync):
                    var selected = (IReadOnlyList<string>)args[1]!;
                    var points = selected.Contains("right") ? 0 : -1;
                    var (percentage, _) = ((ScoringPolicy)args[2]!).Grade(points, 2);
                    return Task.FromResult(new ScoreCalculation(points + 1, points, 2, 2, percentage,
                        points == 0 ? ["q2"] : ["q1", "q2"], [.. selected.Where(a => a.StartsWith("wrong", StringComparison.Ordinal))]));
                default:
                    throw new NotSupportedException(method);
            }
        };
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (_, _) => Task.CompletedTask;
        services.AddInfrastructureServices().AddJobHandlers();
        // This isolated API fixture has no host observation service. Still read the actual settings store.
        services.RemoveAll<FeatureAccess>().AddScoped(sp =>
            FeatureCreationTests.Access(sp.GetRequiredService<ISettingsStore>()));
        services.AddSingleton<IDataProtectionProvider>(_keys);
        services.AddSingleton<ILivePermissionVerifier>(this);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped(_ => _clock.CreateDbContext());
        var defaults = new ScoreConfiguration { NegativeScore = true };
        services.AddSingleton(defaults);
        services.AddSingleton(SettingsBaseline.Default with
        {
            Values = SettingsBaseline.Default.Values with
            {
                Scoring = ExamSessionMutationHost.Rules(defaults), DelayMinutes = 5
            }
        });
        services.AddSingleton(new RefTestExpirationConfiguration());
        services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "v1" });
        services.AddSingleton(new PrivacyChallengeConfiguration());
        services.AddSingleton(new BackgroundJobConfiguration());
        services.AddSingleton(new ReportConfiguration { RecipientEmails = ["staff@example.invalid"] });
        services.AddSingleton(new EmailConfiguration
        {
            BaseUrl = "https://app.example.invalid",
            BrevoApiKey = Guid.NewGuid().ToString("N"), ScheduledDelayMinutes = 5
        });
        services.AddSingleton(EmailLinkTests.Destinations());
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.RemoveAll<IIhfRulesQuestionsService>().AddSingleton(questions);
        services.RemoveAll<IRefTestSubscriptionService>().AddSingleton(subscriptions);
        services.RemoveAll<ILogoService>().AddSingleton<ILogoService>(new EmptyLogo());
        services.RemoveAll<HttpClient>().AddSingleton(_ => new HttpClient(_mail, disposeHandler: false));
        services.RemoveAll<IEmailService>().AddScoped<IEmailService, EmailService>();
    }

    private static Question QuestionFor(string id)
    {
        var suffix = id == "q1" ? "" : "2";
        var phrase = new Dictionary<string, string> { ["en"] = "Practice item" };
        return new Question(id, phrase, [
            new Answer("right" + suffix, phrase) { IsCorrect = true, Number = "A" },
            new Answer("wrong" + suffix, phrase) { IsCorrect = false, Number = "B" }
        ]) { Number = id };
    }

    private sealed class EmptyLogo : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    }

    private sealed class CapturedMail : HttpMessageHandler
    {
        private readonly List<(string Recipient, int Percentage, int Attachments)> _messages = [];

        public int Count => _messages.Count;

        public void AssertDelivery(string recipient, int percentage, params int[] attachments)
        {
            // Assert only nonpersonal facts so a failing check cannot print a recipient or message.
            var matches = _messages.Where(m => m.Recipient == recipient).ToArray();
            Assert.Equal(attachments, matches.Select(m => m.Attachments).ToArray());
            Assert.All(matches.Select(m => m.Percentage), actual => Assert.Equal(percentage, actual));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = json.RootElement;
            var recipient = body.GetProperty("to").EnumerateArray().Single().GetProperty("email").GetString()!;
            var html = WebUtility.HtmlDecode(body.GetProperty("htmlContent").GetString()!);
            var grade = new[] { -50, 0 }.Single(value =>
                html.Contains($"</strong> {value}.00 %</p>", StringComparison.Ordinal));
            var attachments = body.GetProperty("attachment");
            _messages.Add((recipient, grade, attachments.ValueKind == JsonValueKind.Null ? 0 : attachments.GetArrayLength()));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _mail.Dispose();
        _clock.Dispose();
    }
}
