using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QuestPDF.Infrastructure;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the HTTP schema, migrated store, worker claims and rendered outbound messages together.</summary>
public sealed class ExamScoringWorkflowTests : ILivePermissionVerifier
{
    private static readonly int[] Thresholds = [70, 75, 80];
    private static readonly string[] Selected = ["a1", "a2", "a3"];
    private const string Grade = "percentage scoringOutcome passingPercentage";
    private const string ParticipantGrade = Grade + " scoreAvailability reviewAvailability selectedAnswerIds questions { id }";
    private const string StaffGrade = "id percentage scoringOutcome scoringPolicy { passingPercentage }";
    private ScoreConfiguration _defaults = new();
    private readonly List<int> _evaluated = [];
    private int _questionReads;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Three_of_four_keeps_the_reviewed_pass_mark_through_delivery_and_regeneration(bool session)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var options = ExamSessionPersistenceTests.MigrationOptions();
        await using var db = new RefTestManagementContext(options);
        if (db.Database.IsSqlite())
        {
            // Share the lifetime of the in-memory database across independent request and worker scopes.
            await db.Database.OpenConnectionAsync(Cancellation);
            options = new DbContextOptionsBuilder<RefTestManagementContext>(options)
                .UseSqlite(db.Database.GetDbConnection()).Options;
        }
        await db.Database.MigrateAsync(Cancellation);
        await PrivacyNoticeTestData.EnsurePublishedAsync(db, DateTime.UtcNow);
        var factory = new Factory(options);
        using var mail = new CapturedMail();
        await using var app = await StartApiTestServerAsync(factory, services => Configure(services, factory, mail));
        using var client = app.GetTestClient();
        var protection = app.Services.GetRequiredService<IRefTestInvitationTokenProtection>();
        var sessions = new Dictionary<int, Guid>();
        var review = await CallAsync(client, """
            { result: scoreConfiguration { passingPercentage correct inCorrect notAnswered negativeScore penalizeGuessingStrategy } }
            """, null, true);
        Assert.Equal(80, review.GetProperty("passingPercentage").GetInt32());
        foreach (var mark in Thresholds)
        {
            var title = new { name = $"Fixture {mark}" };
            var scoringOverride = mark == 80 ? null : new
            {
                passingPercentage = mark, inCorrect = -1, notAnswered = 0, negativeScore = false, penalizeGuessingStrategy = false
            };
            if (session)
            {
                var response = await MutateAsync(client, "createExamSession", new
                {
                    requestId = Guid.NewGuid(), name = title.name, title, rows = new[] { ExamSessionMutationHost.Row() },
                    selection = "SHARED_RANDOM", numberOfQuestions = 4, maxTimeInMinutes = 30,
                    sendAutomatedInvitations = true, sendAutomatedResults = true, expectedScoringDefaults = review, scoringOverride
                }, "examSessionReceipt { sessionId accepted }", true);
                var receipt = response.GetProperty("examSessionReceipt");
                Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
                sessions.Add(mark, Guid.Parse(receipt.GetProperty("sessionId").GetString()!));
            }
            else
            {
                var response = await MutateAsync(client, "createRefTests", new
                {
                    title, users = new[] { new { firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } },
                    randomQuestionsForEachUser = false, numberOfQuestions = 4, maxTimeInMinutes = 30,
                    sendAutomatedInvitations = true, sendAutomatedResults = true, expectedScoringDefaults = review, scoringOverride
                }, "createRefTestsResult { successfullyCreated }", true);
                Assert.Equal(1, response.GetProperty("createRefTestsResult").GetProperty("successfullyCreated").GetInt32());
            }
        }

        // A new draft sees the current deployment. The token-only browser still takes the reviewed exam.
        _defaults = new() { PassingPercentage = 90 };
        var draft = await CallAsync(client, "{ result: scoreConfiguration { passingPercentage } }", null, true);
        Assert.Equal(90, draft.GetProperty("passingPercentage").GetInt32());
        var attempts = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.ScoringPolicy!.Rules.PassingPercentage, Cancellation);
        Assert.Equal(Thresholds.Length, attempts.Count);
        foreach (var mark in Thresholds)
        {
            var link = protection.Unprotect(attempts[mark].ProtectedInvitationToken!);
            var consent = await MutateAsync(client, "acceptPrivacyNotice",
                await PrivacyNoticeTestData.OfferedChoiceAsync(client, link), "participantRefTest { id noticeReceiptId }");
            Assert.Equal(JsonValueKind.Object, consent.GetProperty("participantRefTest").ValueKind);
            var noticeReceiptId = Guid.Parse(consent.GetProperty("participantRefTest").GetProperty("noticeReceiptId").GetString()!);
            var exchange = await MutateAsync(client, "createRefTestSession", new { token = link },
                "participantSessionDto { sessionToken }");
            var token = exchange.GetProperty("participantSessionDto").GetProperty("sessionToken").GetString();
            var start = await MutateAsync(client, "startRefTest", new { token, noticeReceiptId },
                "participantRefTest { questions { id } }");
            Assert.Equal(4, start.GetProperty("participantRefTest").GetProperty("questions").GetArrayLength());
            var finish = await MutateAsync(client, "completeRefTest",
                new { token, selectedAnswerIds = Selected, language = "en" }, $"participantRefTest {{ {ParticipantGrade} }}");
            AssertScoreOnly(finish.GetProperty("participantRefTest"), mark);
            var reopened = await CallAsync(client, $$"""
                query($token: String!) { result: refTestByToken(token: $token) { ... on ParticipantRefTest { {{ParticipantGrade}} } } }
                """, new { token });
            AssertScoreOnly(reopened, mark);
        }
        Assert.Equal(Thresholds, _evaluated);

        _defaults = new() { PassingPercentage = 90, NotAnswered = -1 };
        var list = await CallAsync(client, $$"""{ result: refTests(first: 10) { nodes { {{StaffGrade}} } } }""", null, true);
        var ids = new List<string>();
        foreach (var row in list.GetProperty("nodes").EnumerateArray())
        {
            var mark = row.GetProperty("scoringPolicy").GetProperty("passingPercentage").GetInt32();
            AssertGrade(row, mark, staff: true);
            var id = row.GetProperty("id").GetString()!;
            ids.Add(id);
            var detail = await CallAsync(client, $$"""
                query($id: ID!) { result: refTest(id: $id) { ... on RefTest { {{StaffGrade}} } } }
                """, new { id }, true);
            Assert.True(JsonElement.DeepEquals(row, detail));
            if (!session) continue;
            var sitting = await CallAsync(client, $$"""
                query($id: UUID!) { result: examSession(id: $id) {
                    settings { scoringPolicy { passingPercentage } }
                    roster(first: 1) { nodes { refTestId {{Grade}} } summary { gradedCount meanPercentage } }
                } }
                """, new { id = sessions[mark] }, true);
            Assert.Equal(mark, sitting.GetProperty("settings").GetProperty("scoringPolicy").GetProperty("passingPercentage").GetInt32());
            var roster = sitting.GetProperty("roster");
            Assert.Equal(1, roster.GetProperty("summary").GetProperty("gradedCount").GetInt32());
            Assert.Equal(75d, roster.GetProperty("summary").GetProperty("meanPercentage").GetDouble());
            var entry = Assert.Single(roster.GetProperty("nodes").EnumerateArray());
            Assert.Equal(id, entry.GetProperty("refTestId").GetString());
            AssertGrade(entry, mark);
        }
        Assert.Equal(Thresholds.Length, ids.Distinct().Count());
        var intents = await db.ResultDeliveryIntents.AsNoTracking().ToDictionaryAsync(i => i.RefTestId, Cancellation);
        Assert.Equal(Thresholds.Length, intents.Count);
        foreach (var attempt in await db.RefTests.AsNoTracking().ToListAsync(Cancellation))
        {
            var intent = intents[attempt.Id];
            Assert.Equal(attempt.CompletionId, intent.CompletionKey);
            Assert.Equal(PublicationContent.Score, intent.Content);
            Assert.True(intent.IsAutomatic);
            Assert.Equal(ResultDeliveryStatus.Queued, intent.Status);
            // Release facts preserve UTC ticks. Native job timestamps in PostgreSQL and
            // MySQL retain whole microseconds, so assert the exact persisted instant there.
            var published = Assert.IsType<DateTime>(attempt.ScorePublishedAtUtc);
            if (db.Database.ProviderName is "MySql.EntityFrameworkCore" or "Npgsql.EntityFrameworkCore.PostgreSQL")
                published = published.AddTicks(-(published.Ticks % TimeSpan.TicksPerMicrosecond));
            Assert.Equal(published, intent.CreatedAtUtc);
            Assert.Null(attempt.ReviewPublishedAtUtc);
            Assert.Null(attempt.ResultsSentAt);
        }
        mail.AssertEmpty();
        var readsBeforeMail = _questionReads;
        foreach (var mark in Thresholds)
        {
            var attempt = attempts[mark];
            var job = await db.Jobs.AsNoTracking().SingleAsync(j =>
                j.JobType == JobType.ResultEmail && j.RefTestId == attempt.Id && j.Status == JobStatus.Pending, Cancellation);
            await DeliverAsync(app.Services, job);
            mail.AssertResult(mark, scoreOnly: true);
        }
        Assert.Equal(readsBeforeMail, _questionReads);
        Assert.Equal(Thresholds.Length, await db.ResultDeliveryIntents.CountAsync(i =>
            i.Content == PublicationContent.Score && i.Status == ResultDeliveryStatus.Accepted && i.AcceptedAtUtc.HasValue,
            Cancellation));
        Assert.Equal(Thresholds.Length, await db.RefTests.CountAsync(t =>
            t.ResultsSentAt.HasValue && !t.ReviewPublishedAtUtc.HasValue, Cancellation));
        foreach (var regeneration in new[] { false, true })
        {
            if (regeneration) _defaults = new() { PassingPercentage = 90, PenalizeGuessingStrategy = true };
            var queued = await MutateAsync(client, "sendReport", new { ids }, "sendReportResult { success refTestCount }", true);
            Assert.True(queued.GetProperty("sendReportResult").GetProperty("success").GetBoolean());
            Assert.Equal(3, queued.GetProperty("sendReportResult").GetProperty("refTestCount").GetInt32());
            var job = await db.Jobs.SingleAsync(j => j.JobType == JobType.ReportEmail && j.Status == JobStatus.Pending, Cancellation);
            await DeliverAsync(app.Services, job);
            mail.AssertReport();
        }
    }

    [Fact]
    public async Task Released_review_renderer_uses_the_frozen_threshold_in_all_four_languages()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        using var mail = new CapturedMail();
        // The real renderer reads enabled languages from the settings store in its request scope.
        using var database = SqliteTestDatabase.Create();
        var factory = SettingsTestFactory.Audited(database);
        await using var app = await StartApiTestServerAsync(factory, services => Configure(services, factory, mail));
        await using var scope = app.Services.CreateAsyncScope();
        var renderer = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var questions = await scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>()
            .GetQuestionsByIdAsync(["q1", "q2", "q3", "q4"], true, true, false, Cancellation);
        var now = DateTime.UtcNow;
        // This synthetic full review is independent of the pending reviews in the workflow above.
        foreach (var mark in Thresholds)
        {
            var rules = new ScoringPolicy(new(mark, 1, -1, 0, false, false), ScoringOrigin.Override, now, 1);
            var (percentage, passed) = rules.Grade(3, 4);
            var outcome = passed ? ScoringOutcome.Passed : ScoringOutcome.Failed;
            Assert.True(await renderer.SendRefTestResultsAsync(Guid.NewGuid(), Participant.FirstName, Participant.Email,
                3, 3, 4, 4, percentage, [.. Selected], ["q4"], [], questions, false, Cancellation, outcome, rules,
                _ => Task.FromResult(true)));
            mail.AssertResult(mark);
        }
    }

    private static void AssertScoreOnly(JsonElement row, int mark)
    {
        AssertGrade(row, mark);
        Assert.Equal("RELEASED", row.GetProperty("scoreAvailability").GetString());
        Assert.Equal("PENDING", row.GetProperty("reviewAvailability").GetString());
        Assert.Empty(row.GetProperty("questions").EnumerateArray());
        Assert.Empty(row.GetProperty("selectedAnswerIds").EnumerateArray());
    }

    private static void AssertGrade(JsonElement row, int mark, bool staff = false)
    {
        Assert.Equal(75d, row.GetProperty("percentage").GetDouble());
        Assert.Equal(mark <= 75 ? "PASSED" : "FAILED", row.GetProperty("scoringOutcome").GetString());
        Assert.Equal(mark, (staff ? row.GetProperty("scoringPolicy") : row).GetProperty("passingPercentage").GetInt32());
    }

    private static Task<JsonElement> MutateAsync(HttpClient client, string operation, object input, string fields, bool staff = false) =>
        CallAsync(client, $$"""
            mutation($input: {{char.ToUpperInvariant(operation[0]) + operation[1..]}}Input!) {
              result: {{operation}}(input: $input) { {{fields}} }
            }
            """, new { input }, staff);

    private static async Task<JsonElement> CallAsync(HttpClient client, string query, object? variables, bool staff = false)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(client, query, variables, Cancellation,
            staff ? [Permissions.RefTests.All] : []);
        Assert.Empty(GraphQlErrors(result).Select(e =>
            e.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("code", out var code)
                ? code.GetString() : "GraphQL error without a code"));
        return result.RootElement.GetProperty("data").GetProperty("result").Clone();
    }

    private static async Task DeliverAsync(IServiceProvider provider, Job queued)
    {
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queue = services.GetRequiredService<IJobQueueStore>();
        var job = await queue.ClaimJobAsync(queued.Id, 3, TimeSpan.FromMinutes(1), Cancellation);
        Assert.NotNull(job);
        services.GetRequiredService<JobExecutionContext>().CurrentJobId = job.Id;
        await services.GetRequiredKeyedService<IJobHandler>(job.JobType).HandleAsync(job, Cancellation);
        job.MarkAsCompleted(DateTime.UtcNow);
        await queue.SaveChangesAsync(Cancellation);
    }

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
        CancellationToken cancellationToken = default) => Task.FromResult(true);

    private void Configure(IServiceCollection services, IDbContextFactory<RefTestManagementContext> factory, CapturedMail mail)
    {
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            switch (method)
            {
                case nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync):
                    return Task.FromResult(new List<string> { "q1", "q2", "q3", "q4" });
                case nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync):
                    _questionReads++;
                    return Task.FromResult(((IReadOnlyList<string>)args[0]!).Select(id =>
                        new Question(id, new Dictionary<string, string> { ["en"] = "Practice item" },
                            [new Answer($"a{id[1]}", new Dictionary<string, string> { ["en"] = "Official option" })
                                { IsCorrect = true, Number = "A" }]) { Number = id }).ToList());
                case nameof(IIhfRulesQuestionsService.CalculateScoreAsync):
                    Assert.Equal(Selected, Assert.IsAssignableFrom<IReadOnlyList<string>>(args[1]));
                    _evaluated.Add(Assert.IsType<ScoringPolicy>(args[2]).Rules.PassingPercentage);
                    return Task.FromResult(new ScoreCalculation(3, 3, 4, 4, 75, ["q4"], []));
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
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ILivePermissionVerifier>(this);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped(_ => factory.CreateDbContext());
        services.AddTransient(_ => _defaults);
        services.AddTransient(_ => SettingsBaseline.Default with
        {
            Values = SettingsBaseline.Default.Values with { Scoring = ExamSessionMutationHost.Rules(_defaults) }
        });
        services.AddSingleton(new RefTestExpirationConfiguration());
        services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "v1" });
        services.AddSingleton(new PrivacyChallengeConfiguration());
        services.AddSingleton(new BackgroundJobConfiguration());
        services.AddSingleton(new ReportConfiguration { RecipientEmails = ["staff@example.invalid"] });
        services.AddSingleton(new EmailConfiguration
        {
            BaseUrl = "https://app.example.invalid",
            BrevoApiKey = Guid.NewGuid().ToString("N")
        });
        services.AddSingleton(EmailLinkTests.Destinations());
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        // Development validates every registration, including any shadowed outbound clients.
        services.RemoveAll<IIhfRulesQuestionsService>().AddSingleton(questions);
        services.RemoveAll<IRefTestSubscriptionService>().AddSingleton(subscriptions);
        services.RemoveAll<ILogoService>().AddSingleton<ILogoService>(new EmptyLogo());
        services.RemoveAll<HttpClient>().AddSingleton(_ => new HttpClient(mail));
        services.RemoveAll<IEmailService>().AddScoped<IEmailService, EmailService>();
    }

    private sealed class Factory(DbContextOptions<RefTestManagementContext> options) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => new(options);
    }

    private sealed class EmptyLogo : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    }

    /// <summary>Intercept the rendered provider request. No transport, address or message leaves the test.</summary>
    private sealed class CapturedMail : HttpMessageHandler
    {
        private readonly Queue<JsonElement> _messages = [];

        public void AssertEmpty() => Assert.Empty(_messages);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            _messages.Enqueue(json.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        public void AssertResult(int mark, bool scoreOnly = false)
        {
            var message = _messages.Dequeue();
            var html = WebUtility.HtmlDecode(message.GetProperty("htmlContent").GetString()!);
            var attachments = message.GetProperty("attachment");
            if (scoreOnly)
            {
                Assert.Equal(JsonValueKind.Null, attachments.ValueKind);
                Assert.DoesNotContain("PDF", html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("PDF", message.GetProperty("textContent").GetString(), StringComparison.OrdinalIgnoreCase);
                Assert.True(Guid.TryParse(message.GetProperty("headers").GetProperty("idempotencyKey").GetString(), out _));
            }
            else
                Assert.Equal(4, attachments.GetArrayLength());
            var translations = new TranslationService();
            foreach (var language in LanguageConfiguration.CreateDefault().EnabledLanguages)
            {
                var labels = translations.GetEmailResultsTranslations(language);
                Assert.True(html.Contains(labels[mark <= 75 ? "scoringPassed" : "scoringFailed"], StringComparison.Ordinal));
                Assert.True(html.Contains($"{labels["scoringThreshold"]}:</strong> {mark} %", StringComparison.Ordinal));
                if (scoreOnly)
                    Assert.Contains(labels["scoreOnlyText"], html, StringComparison.Ordinal);
                else
                {
                    Assert.DoesNotContain(labels["scoreOnlyText"], html, StringComparison.Ordinal);
                    Assert.Contains(labels["pdfNote"], html, StringComparison.Ordinal);
                    AssertPdf(attachments.EnumerateArray().Single(a =>
                        a.GetProperty("name").GetString()!.EndsWith($"_{language}.pdf", StringComparison.OrdinalIgnoreCase)));
                }
            }
            Assert.Empty(_messages);
        }

        public void AssertReport()
        {
            var attachments = _messages.Dequeue().GetProperty("attachment").EnumerateArray().ToList();
            Assert.Equal(2, attachments.Count);
            AssertPdf(attachments.Single(a => a.GetProperty("name").GetString()!.EndsWith(".pdf", StringComparison.Ordinal)));
            var sheet = attachments.Single(a => a.GetProperty("name").GetString()!.EndsWith(".xlsx", StringComparison.Ordinal));
            using var book = new XLWorkbook(new MemoryStream(sheet.GetProperty("content").GetBytesFromBase64()));
            var rows = book.Worksheet("RefTests").Range("L5:N7").Rows().OrderBy(r => r.Cell(3).GetDouble()).ToList();
            Assert.Equal([70d, 75d, 80d], rows.Select(r => r.Cell(3).GetDouble()));
            Assert.Equal(["Passed", "Passed", "Failed"], rows.Select(r => r.Cell(2).GetString()));
            Assert.All(rows, row => Assert.Equal(75d, row.Cell(1).GetDouble()));
            Assert.Empty(_messages);
        }

        private static void AssertPdf(JsonElement attachment) =>
            Assert.True(attachment.GetProperty("content").GetBytesFromBase64().AsSpan().StartsWith("%PDF"u8));
    }
}
