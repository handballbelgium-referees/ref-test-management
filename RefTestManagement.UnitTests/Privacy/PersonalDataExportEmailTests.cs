using System.Data.Common;
using System.Net;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PersonalDataExportEmailTests
{
    private const string ParticipantEmail = "ada@example.org";
    private static readonly string ChallengeKey = new('B', 43);
    private static readonly RefTestWindow Window = new(
        new DateTime(2027, 3, 25, 8, 15, 23, DateTimeKind.Utc),
        new DateTime(2027, 4, 1, 16, 5, 47, DateTimeKind.Utc),
        "UTC"); // Legacy saved zone. The email should still show Brussels offsets.

    [Fact]
    public async Task ChallengeEmailContainsEveryEnabledLanguageAndLanguageSpecificConfirmationLinks()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);

        await service.SendPersonalDataExportVerificationAsync(
            ParticipantEmail,
            ChallengeKey,
            DateTime.UtcNow.AddHours(24),
            _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);

        using var providerRequest = JsonDocument.Parse(handler.RequestBody!);
        var root = providerRequest.RootElement;
        var html = root.GetProperty("htmlContent").GetString()!;

        Assert.Equal(
            "Confirm your personal data export request",
            root.GetProperty("subject").GetString());
        AssertSharedMailboxGuidance(html);
        foreach (var language in new[] { "en", "nl", "fr", "de" })
        {
            var expectedLink =
                $"https://app.example.org/privacy/export-confirmation?lang={language}#{ChallengeKey}";
            Assert.Contains($"href='{expectedLink}'", html, StringComparison.Ordinal);
        }

        Assert.Contains("Confirm your email address", html, StringComparison.Ordinal);
        Assert.Contains("Bevestig uw e-mailadres", html, StringComparison.Ordinal);
        Assert.Contains("Confirmez votre adresse e-mail", html, StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Bestätigen Sie Ihre E-Mail-Adresse"),
            html,
            StringComparison.Ordinal);
        Assert.Contains("Confirm request", html, StringComparison.Ordinal);
        Assert.Contains("Aanvraag bevestigen", html, StringComparison.Ordinal);
        Assert.Contains("Confirmer la demande", html, StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Anfrage bestätigen"),
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain(ParticipantEmail, html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithdrawalChallengeEmailUsesLocalizedLinksAndRedactsRecipientFromItsBody()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);

        await service.SendPrivacyWithdrawalVerificationAsync(
            ParticipantEmail,
            ChallengeKey,
            DateTime.UtcNow.AddHours(24),
            _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);

        using var providerRequest = JsonDocument.Parse(handler.RequestBody!);
        var root = providerRequest.RootElement;
        var html = root.GetProperty("htmlContent").GetString()!;
        Assert.Equal("Confirm your consent withdrawal request", root.GetProperty("subject").GetString());

        foreach (var language in new[] { "en", "nl", "fr", "de" })
        {
            var expectedLink =
                $"https://app.example.org/privacy/withdrawal-confirmation?lang={language}#{ChallengeKey}";
            Assert.Contains($"href='{expectedLink}'", html, StringComparison.Ordinal);
        }

        Assert.Contains("Confirm withdrawal", html, StringComparison.Ordinal);
        Assert.Contains("Intrekking bevestigen", html, StringComparison.Ordinal);
        Assert.Contains("Confirmer le retrait", html, StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Widerruf bestätigen"),
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain(ParticipantEmail, html, StringComparison.OrdinalIgnoreCase);

        var translations = new TranslationService();
        foreach (var language in new[] { "en", "nl", "fr", "de" })
        {
            var localized = translations.GetEmailPrivacyWithdrawalVerificationTranslations(language);
            Assert.False(string.IsNullOrWhiteSpace(localized["subject"]));
            Assert.False(string.IsNullOrWhiteSpace(localized["introText"]));
            Assert.Contains("{0}", localized["expiryNote"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task VerificationEmailsSkipProviderWhenFinalDeliverabilityCheckFails()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var finalCheckCount = 0;
        Task<bool> RejectFinalCheck(CancellationToken _)
        {
            finalCheckCount++;
            return Task.FromResult(false);
        }

        Assert.False(await service.SendPersonalDataExportVerificationAsync(
            ParticipantEmail,
            ChallengeKey,
            DateTime.UtcNow.AddHours(24),
            RejectFinalCheck,
            TestContext.Current.CancellationToken));
        Assert.False(await service.SendPrivacyWithdrawalVerificationAsync(
            ParticipantEmail,
            ChallengeKey,
            DateTime.UtcNow.AddHours(24),
            RejectFinalCheck,
            TestContext.Current.CancellationToken));

        Assert.Equal(2, finalCheckCount);
        Assert.Null(handler.RequestBody);
    }

    [Theory]
    [InlineData(true, "conflict")]
    [InlineData(false, "conflict")]
    [InlineData(true, "version")]
    [InlineData(false, "version")]
    [InlineData(true, "unavailable")]
    [InlineData(false, "unavailable")]
    [InlineData(true, "unavailable", 2)]
    [InlineData(false, "unavailable", 2)]
    public async Task ChallengeHandoffRechecksTheRenderedVersionAndMailboxBeforeCallingTheProvider(
        bool withdrawal, string change, int maxAttempts = 1)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var protection = new PersonalDataExportKeyProtection(new EphemeralDataProtectionProvider());
        var title = RefTestTitle.Create("Fixture");
        RefTest Exam(string firstName) => RefTest.Create(title.Id, firstName, "Fixture", ParticipantEmail,
            1, 15, ["q1"], false, false);
        var now = DateTime.UtcNow;
        var protectedKey = protection.Protect(ChallengeKey);
        Job job;
        await using (var seed = database.CreateContext())
        {
            seed.RefTestTitles.Add(title);
            seed.RefTests.Add(Exam("First"));
            if (withdrawal)
            {
                var challenge = PrivacyWithdrawalChallenge.Create(ParticipantEmail,
                    PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(ParticipantEmail)),
                    ChallengeKey, protectedKey, now, now.AddHours(1), 1);
                seed.PrivacyWithdrawalChallenges.Add(challenge);
                job = Job.Create(JobType.PrivacyWithdrawalChallengeEmail,
                    JsonSerializer.Serialize(new PrivacyWithdrawalChallengeEmailPayload(challenge.Id), JsonSerializerOptions.Web));
            }
            else
            {
                var request = PersonalDataExportRequest.Create(ParticipantEmail, ChallengeKey, protectedKey, now, now.AddHours(1));
                seed.PersonalDataExportRequests.Add(request);
                job = Job.Create(JobType.PersonalDataExportChallengeEmail,
                    JsonSerializer.Serialize(new PersonalDataExportChallengeEmailPayload(request.Id), JsonSerializerOptions.Web));
            }
            if (change == "unavailable")
                job.MarkAsProcessing(TimeSpan.FromMinutes(5), now);
            seed.Jobs.Add(job);
            await seed.SaveChangesAsync(ct);
        }

        var provider = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(provider);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        async Task DispatchAsync(params IInterceptor[] interceptors)
        {
            await using var db = database.CreateContext(interceptors);
            IJobHandler handler = withdrawal
                ? new PrivacyWithdrawalChallengeEmailJobHandler(db, service, protection,
                    new BackgroundJobConfiguration { MaxAttempts = maxAttempts }, NullLogger<PrivacyWithdrawalChallengeEmailJobHandler>.Instance)
                : new PersonalDataExportChallengeEmailJobHandler(db, service, protection,
                    NullLogger<PersonalDataExportChallengeEmailJobHandler>.Instance);
            var active = await db.Jobs.SingleAsync(ct);
            if (change == "unavailable" && interceptors.Length != 0)
            {
                Assert.Equal(JobStatus.Processing, active.Status);
                if (withdrawal)
                    await Assert.ThrowsAsync<PrivacyWithdrawalEmailDeliveryException>(() => handler.HandleAsync(active, ct));
                else
                    await Assert.ThrowsAsync<PersonalDataExportEmailDeliveryException>(() => handler.HandleAsync(active, ct));

                // The worker still owns this tracked instance after the gate rolls back.
                active.MarkAsFailed("Challenge check unavailable.", maxAttempts);
                await db.SaveChangesAsync(ct);
                return;
            }
            await handler.HandleAsync(active, ct);
        }

        var hook = new BeforeChallengeCheck(async token =>
        {
            if (change == "unavailable") throw new InvalidOperationException("Check failed.");
            await using var other = database.CreateContext();
            if (change == "conflict")
            {
                other.RefTests.Add(Exam("Second"));
                await other.SaveChangesAsync(token);
            }
            else if (withdrawal)
                await other.PrivacyWithdrawalChallenges.ExecuteUpdateAsync(
                    update => update.SetProperty(r => r.Version, r => r.Version + 1), token);
            else
                await other.PersonalDataExportRequests.ExecuteUpdateAsync(
                    update => update.SetProperty(r => r.Version, r => r.Version + 1), token);
        });
        await DispatchAsync(hook);

        Assert.Equal(0, provider.Calls);
        await using var read = database.CreateContext();
        var state = withdrawal
            ? await read.PrivacyWithdrawalChallenges.Select(c =>
                new { c.Email, c.KeyHash, c.ProtectedDeliveryKey, c.DeliveryAttemptCount }).SingleAsync(ct)
            : await read.PersonalDataExportRequests.Select(c =>
                new { c.Email, c.KeyHash, c.ProtectedDeliveryKey, c.DeliveryAttemptCount }).SingleAsync(ct);
        Assert.Equal(0, state.DeliveryAttemptCount);
        if (change == "conflict")
        {
            Assert.Empty(state.Email);
            Assert.Null(state.KeyHash);
            Assert.Null(state.ProtectedDeliveryKey);
            Assert.Equal(JobStatus.Cancelled, (await read.Jobs.SingleAsync(ct)).Status);
            Assert.Equal(MailboxReviewReason.ConflictingRecords, (await read.MailboxReviewRequirements.SingleAsync(ct)).Reason);
            return;
        }

        Assert.False(await read.MailboxReviewRequirements.AnyAsync(ct));
        Assert.NotNull(state.KeyHash);
        Assert.Equal(protectedKey, state.ProtectedDeliveryKey);
        if (change == "unavailable")
        {
            var failed = await read.Jobs.SingleAsync(ct);
            Assert.Equal(1, failed.Attempts);
            Assert.Null(failed.LockedUntil);
            Assert.Equal(maxAttempts == 1 ? JobStatus.Failed : JobStatus.Pending, failed.Status);
            Assert.Equal(job.Payload, failed.Payload);
            if (maxAttempts == 1) return;
            failed.MarkAsProcessing(TimeSpan.FromMinutes(5));
            await read.SaveChangesAsync(ct);
        }
        await DispatchAsync();
        await DispatchAsync();
        Assert.Equal(1, provider.Calls);
    }

    private sealed class BeforeChallengeCheck(Func<CancellationToken, Task> change) : DbTransactionInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await change(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task InvitationEmailUsesFragmentCredentialsAndLanguageSpecificLinks()
    {
        var token = new string('a', 32);
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);

        var wasAccepted = await service.SendRefTestInvitationAsync(
            Guid.NewGuid(),
            "Referee <A> & <B>",
            ParticipantEmail,
            token,
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            Window,
            static _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);

        Assert.True(wasAccepted);
        using var providerRequest = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal(JsonValueKind.Null, providerRequest.RootElement.GetProperty("scheduledAt").ValueKind);
        var html = providerRequest.RootElement.GetProperty("htmlContent").GetString()!;
        Assert.Contains("Referee &lt;A&gt; &amp; &lt;B&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Referee <A>", html, StringComparison.Ordinal);
        AssertLocalizedWindows(html);
        Assert.DoesNotContain("valid for", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Time Limit:</strong> 30 minutes", html, StringComparison.Ordinal);
        Assert.Contains("Tijdslimiet:</strong> 30 minuten", html, StringComparison.Ordinal);
        Assert.Contains("Limite de Temps:</strong> 30 minutes", html, StringComparison.Ordinal);
        Assert.Contains("Zeitlimit:</strong> 30 Minuten", html, StringComparison.Ordinal);
        Assert.Contains("including approved extensions", html, StringComparison.Ordinal);
        Assert.Contains("inclusief goedgekeurde verlengingen", html, StringComparison.Ordinal);
        Assert.Contains("y compris les prolongations accordées", html, StringComparison.Ordinal);
        Assert.Contains("einschließlich genehmigter Verlängerungen", html, StringComparison.Ordinal);
        foreach (var language in new[] { "en", "nl", "fr", "de" })
        {
            var expectedLink = $"https://app.example.org/ref-test?lang={language}#{token}";
            Assert.Contains($"href='{expectedLink}'", html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain($"/ref-test/{token}", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeniedInvitationNeverReachesTheProvider()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var checks = 0;
        var accepted = await service.SendRefTestInvitationAsync(
            Guid.NewGuid(), "Referee", ParticipantEmail, new string('t', 32), 10, 30, Window,
            cancellationToken =>
            {
                checks++;
                Assert.Equal(TestContext.Current.CancellationToken, cancellationToken);
                return Task.FromResult(false);
            }, TestContext.Current.CancellationToken);

        Assert.False(accepted);
        Assert.Equal(1, checks);
        Assert.Null(handler.RequestBody);
    }

    [Fact]
    public async Task CancellationDuringInvitationRecheckPreventsProviderHandoff()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SendRefTestInvitationAsync(
            Guid.NewGuid(), "Referee", ParticipantEmail, new string('t', 32), 10, 30, Window,
            _ =>
            {
                cancellation.Cancel();
                return Task.FromResult(true);
            }, cancellation.Token));

        Assert.Null(handler.RequestBody);
    }

    [Theory]
    [InlineData("notification")]
    [InlineData("approved")]
    [InlineData("rejected")]
    public async Task ApprovalMailShowsEachLocalizedWindowAndEscapesParticipantData(string kind)
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var other = Window with { OpensAtUtc = Window.OpensAtUtc.AddMinutes(25) };
        List<(string FullName, string Email, RefTestWindow Window)> items =
            [("Referee <A>", ParticipantEmail, Window), ("Referee <B>", "other@example.org", other)];

        if (kind == "notification")
            await service.SendApprovalNotificationAsync("Reviewer", "review@example.org", "Creator", "Season", items,
                "https://app.example.org", static _ => Task.FromResult(true), TestContext.Current.CancellationToken);
        else
            await service.SendApprovalDecisionAsync("Creator", "review@example.org", "Reviewer", kind == "approved",
                kind == "rejected" ? "Reschedule" : null, "Season", items,
                static _ => Task.FromResult(true), TestContext.Current.CancellationToken);

        using var request = JsonDocument.Parse(handler.RequestBody!);
        var html = request.RootElement.GetProperty("htmlContent").GetString()!;
        Assert.Contains("Referee &lt;A&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Referee <B>", html, StringComparison.Ordinal);
        AssertLocalizedWindows(html);
        Assert.Contains(other.Format(other.OpensAtUtc, "en"), WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedApprovalRowsPreventProviderSubmission(bool notification)
    {
        var http = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(http);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var ct = TestContext.Current.CancellationToken;
        List<(string FullName, string Email, RefTestWindow Window)> items = [("Test", ParticipantEmail, Window)];
        var delivered = notification
            ? await service.SendApprovalNotificationAsync("Reviewer", "review@example.invalid", "Creator", null,
                items, "https://app.example.invalid", static _ => Task.FromResult(false), ct)
            : await service.SendApprovalDecisionAsync("Creator", "review@example.invalid", "Reviewer", true,
                null, null, items, static _ => Task.FromResult(false), ct);
        Assert.False(delivered);
        Assert.Null(http.RequestBody);
    }

    private static void AssertLocalizedWindows(string html)
    {
        // Brussels switches from UTC+01 to UTC+02 between the two instants.
        var decoded = WebUtility.HtmlDecode(html);
        foreach (var (language, opens, before) in new[]
                 {
                     ("en", "Opens", "Start before"),
                     ("nl", "Opent op", "Start vóór"),
                     ("fr", "Ouverture", "Commencez avant"),
                     ("de", "Geöffnet ab", "Start vor")
                 })
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
            var start = Window.OpensAtUtc.AddHours(1).ToString("G", culture);
            var end = Window.StartBeforeUtc.AddHours(2).ToString("G", culture);
            Assert.Contains($"{opens}:</strong> {start} Europe/Brussels (UTC+01:00)", decoded, StringComparison.Ordinal);
            Assert.Contains($"{before}:</strong> {end} Europe/Brussels (UTC+02:00)", decoded, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RejectedInvitationReturnsFailureAndLogsOnlyTheProviderStatus()
    {
        var token = new string('t', 32);
        var providerResponse = $"Provider echoed /ref-test?lang=en#{token} and {ParticipantEmail}.";
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.BadRequest, providerResponse);
        using var client = new HttpClient(handler);
        using var loggerProvider = new DiagnosticCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var service = CreateService(client, loggerFactory.CreateLogger<EmailService>());

        var wasAccepted = await service.SendRefTestInvitationAsync(
            Guid.NewGuid(),
            "Ada Lovelace",
            ParticipantEmail,
            token,
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            Window,
            static _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);

        Assert.False(wasAccepted);
        Assert.Equal(1, handler.Calls);
        AssertMailFailure(loggerProvider, "MAIL_REJECTED", "Invitation", 400, providerResponse, token);
    }

    [Fact]
    public async Task ProviderSubmissionExceptionDoesNotLogItsMessageOrInvitationToken()
    {
        var token = new string('e', 32);
        var providerError = $"Provider echoed /ref-test?lang=en#{token}.";
        var handler = new RecordingHttpMessageHandler(
            HttpStatusCode.Accepted,
            exception: new HttpRequestException(providerError));
        using var client = new HttpClient(handler);
        using var loggerProvider = new DiagnosticCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var service = CreateService(client, loggerFactory.CreateLogger<EmailService>());

        var exception = await Assert.ThrowsAsync<EmailException>(() =>
            service.SendRefTestInvitationAsync(
                Guid.NewGuid(),
                "Ada Lovelace",
                ParticipantEmail,
                token,
                numberOfQuestions: 10,
                maxTimeInMinutes: 30,
                Window,
                static _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));

        Assert.Equal(1, handler.Calls);
        Assert.False(exception.ConfirmedRejection);
        Assert.Null(exception.StatusCode);
        Assert.Null(exception.InnerException);
        Assert.True(exception.Message == "Email delivery failed.");
        AssertMailFailure(loggerProvider, "DISPATCH_UNCERTAIN", "Invitation", null, providerError, token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultEmailReturnsWhetherTheProviderAcceptedSubmission(bool scoreOnly)
    {
        using var acceptedClient = new HttpClient(new RecordingHttpMessageHandler(HttpStatusCode.Accepted));
        using var rejectedClient = new HttpClient(new RecordingHttpMessageHandler(HttpStatusCode.BadRequest));
        var acceptedService = CreateService(acceptedClient, NullLogger<EmailService>.Instance);
        var rejectedService = CreateService(rejectedClient, NullLogger<EmailService>.Instance);

        var accepted = await SendResultEmailAsync(acceptedService, scoreOnly: scoreOnly);
        var rejected = await SendResultEmailAsync(rejectedService, scoreOnly: scoreOnly);

        Assert.True(accepted);
        Assert.False(rejected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbiguousResultDeliveryRequiresReconciliationAndKeepsTheSameProviderKey(bool scoreOnly)
    {
        var job = new JobExecutionContext { CurrentJobId = Guid.NewGuid() };
        string? key = null;
        var checks = 0;
        foreach (var status in new[] { HttpStatusCode.TemporaryRedirect, HttpStatusCode.RequestTimeout,
                     HttpStatusCode.BadGateway, HttpStatusCode.Accepted })
        {
            var handler = new RecordingHttpMessageHandler(status,
                exception: status == HttpStatusCode.Accepted ? new TaskCanceledException() : null);
            using var client = new HttpClient(handler);
            var service = CreateService(client, NullLogger<EmailService>.Instance, job);
            await Assert.ThrowsAsync<EmailException>(() => SendResultEmailAsync(service, _ =>
            {
                checks++;
                return Task.FromResult(true);
            }, scoreOnly));
            using var request = JsonDocument.Parse(handler.RequestBody!);
            var actual = request.RootElement.GetProperty("headers").GetProperty("idempotencyKey").GetString();
            Assert.True(Guid.TryParse(actual, out _));
            key ??= actual;
            Assert.Equal(key, actual);
        }
        Assert.Equal(4, checks);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("approval-notification")]
    [InlineData("approval-decision")]
    [InlineData("invitation")]
    [InlineData("report", HttpStatusCode.Redirect)]
    [InlineData("approval-notification", HttpStatusCode.Redirect)]
    [InlineData("approval-decision", HttpStatusCode.Redirect)]
    [InlineData("invitation", HttpStatusCode.Redirect)]
    public async Task OptionalMailDoesNotClassifyAmbiguousResponsesAsARejection(
        string kind, HttpStatusCode status = HttpStatusCode.BadGateway)
    {
        using var client = new HttpClient(new RecordingHttpMessageHandler(status));
        var service = CreateService(client, NullLogger<EmailService>.Instance,
            new JobExecutionContext { CurrentJobId = Guid.NewGuid() });
        var failure = await Assert.ThrowsAsync<EmailException>(() => kind == "invitation"
            ? service.SendRefTestInvitationAsync(Guid.NewGuid(), "Fixture", ParticipantEmail,
                new string('t', 32), 10, 30, Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken)
            : SendJobBackedEmailAsync(service, kind));
        Assert.False(failure.ConfirmedRejection);
    }

    [Theory]
    [InlineData("report", true)]
    [InlineData("report", false)]
    [InlineData("approval-notification", true)]
    [InlineData("approval-notification", false)]
    [InlineData("approval-decision", true)]
    [InlineData("approval-decision", false)]
    public async Task JobBackedEmailLogsSuccessOnlyAfterProviderAcceptance(
        string emailType,
        bool providerAccepts)
    {
        var providerResponse = $"Provider echoed a private value and {ParticipantEmail}.";
        var statusCode = providerAccepts ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest;
        using var client = new HttpClient(new RecordingHttpMessageHandler(statusCode, providerResponse));
        using var loggerProvider = new DiagnosticCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var service = CreateService(client, loggerFactory.CreateLogger<EmailService>());

        if (providerAccepts)
        {
            await SendJobBackedEmailAsync(service, emailType);
            AssertSafeMail(loggerProvider, providerResponse);
            Assert.Single(loggerProvider.Entries, entry => entry.Rendered == "Email sent successfully");
            Assert.Equal(emailType == "report", loggerProvider.Entries.Any(entry => entry.Rendered == "Report email sent"));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<EmailException>(() => SendJobBackedEmailAsync(service, emailType));
            Assert.True(failure.ConfirmedRejection);
            Assert.Equal((int)statusCode, failure.StatusCode);
            AssertMailFailure(loggerProvider, "MAIL_REJECTED", emailType == "report" ? "Report" : "Approval",
                (int)statusCode, providerResponse);
        }
    }

    [Fact]
    public async Task JobBackedEmailSubmissionFailurePropagatesWithoutSuccessLog()
    {
        var providerError = $"Provider transport failure for {ParticipantEmail}.";
        using var client = new HttpClient(new RecordingHttpMessageHandler(
            HttpStatusCode.Accepted,
            exception: new HttpRequestException(providerError)));
        using var loggerProvider = new DiagnosticCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var service = CreateService(client, loggerFactory.CreateLogger<EmailService>());

        await Assert.ThrowsAsync<EmailException>(() =>
            SendJobBackedEmailAsync(service, "approval-notification"));

        AssertMailFailure(loggerProvider, "DISPATCH_UNCERTAIN", "Approval", null, providerError);
    }

    [Fact]
    public async Task ChallengeEmailProviderFailureDoesNotLogTheRawKeyOrRecipient()
    {
        var providerResponse =
            $"Provider echoed {ChallengeKey} and {ParticipantEmail} from the rejected message.";
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.BadRequest, providerResponse);
        using var client = new HttpClient(handler);
        using var loggerProvider = new DiagnosticCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var service = CreateService(client, loggerFactory.CreateLogger<EmailService>());

        var exception = await Assert.ThrowsAsync<EmailException>(() =>
            service.SendPersonalDataExportVerificationAsync(
                ParticipantEmail,
                ChallengeKey,
                DateTime.UtcNow.AddHours(24),
                _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));

        AssertMailFailure(loggerProvider, "MAIL_REJECTED", "Verification", 400, ChallengeKey, providerResponse);
        Assert.True(exception.Message == "Email delivery failed.");
        Assert.True(exception.ConfirmedRejection);
        Assert.Equal(400, exception.StatusCode);
    }

    [Fact]
    public async Task VerificationGatewayFailurePreservesRetryWithoutClaimingProviderRefusal()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.BadGateway, DiagnosticCapture.Marker);
        using var client = new HttpClient(handler);
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var service = CreateService(client, factory.CreateLogger<EmailService>());

        var failure = await Assert.ThrowsAsync<EmailException>(() =>
            service.SendPersonalDataExportVerificationAsync(ParticipantEmail, ChallengeKey, DateTime.UtcNow.AddHours(24),
                static _ => Task.FromResult(true), TestContext.Current.CancellationToken));

        Assert.Equal(1, handler.Calls);
        Assert.True(failure.ConfirmedRejection); // Existing non-reconciling verification retry contract.
        Assert.Equal(502, failure.StatusCode);
        AssertMailFailure(capture, "MAIL_FAILED", "Verification", 502, ChallengeKey);
    }

    [Fact]
    public async Task GatewayLossAfterExportHandoffIsUncertainAndNeverLogsAttachmentContent()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.BadGateway, DiagnosticCapture.Marker);
        using var client = new HttpClient(handler);
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var service = CreateService(client, factory.CreateLogger<EmailService>());
        var document = System.Text.Encoding.UTF8.GetBytes(DiagnosticCapture.Marker);

        var failure = await Assert.ThrowsAsync<EmailException>(() =>
            service.SendPersonalDataExportAsync(ParticipantEmail, [new EmailAttachment("export.pdf", document)],
                static _ => Task.FromResult(true), TestContext.Current.CancellationToken));

        Assert.Equal(1, handler.Calls);
        Assert.False(failure.ConfirmedRejection);
        AssertMailFailure(capture, "DISPATCH_UNCERTAIN", "Export", 502, Convert.ToBase64String(document));
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, true)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task FailedLoggerCannotUndoProviderEvidence(HttpStatusCode status, bool accepted)
    {
        const string duplicate = """{"code":"duplicate_parameter","message":"idempotencyKey already used"}""";
        var handler = new RecordingHttpMessageHandler(status, duplicate);
        using var client = new HttpClient(handler);
        var logger = new FailingLogger();
        var service = CreateService(client, logger, new JobExecutionContext { CurrentJobId = Guid.NewGuid() });

        if (accepted)
            await SendJobBackedEmailAsync(service, "report");
        else
        {
            var failure = await Assert.ThrowsAsync<EmailException>(() => SendJobBackedEmailAsync(service, "report"));
            Assert.True(failure.ConfirmedRejection);
            Assert.Equal(403, failure.StatusCode);
        }

        Assert.Equal(1, handler.Calls);
        Assert.Equal(accepted ? 2 : 1, logger.Attempts);
    }

    [Fact]
    public async Task DeliveryEmailUsesOnlyTheVerifiedRecipientAndAttachesAllNumberedPdfs()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var attachments = new List<EmailAttachment>
        {
            new("PersonalDataExport_Part_001_of_002.pdf", [1, 2, 3]),
            new("PersonalDataExport_Part_002_of_002.pdf", [4, 5, 6])
        };
        var wasSent = await service.SendPersonalDataExportAsync(
            ParticipantEmail,
            attachments,
            static _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);
        Assert.True(wasSent);

        using var providerRequest = JsonDocument.Parse(handler.RequestBody!);
        var root = providerRequest.RootElement;
        Assert.Equal(
            [ParticipantEmail],
            root.GetProperty("to").EnumerateArray()
                .Select(recipient => recipient.GetProperty("email").GetString())
                .ToArray());
        Assert.Equal(
            "Your personal data export",
            root.GetProperty("subject").GetString());
        var html = root.GetProperty("htmlContent").GetString()!;
        AssertSharedMailboxGuidance(html);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Your RefTest personal data"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Uw RefTest-persoonsgegevens"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Vos données personnelles RefTest"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Ihre RefTest-Daten"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Attached is the PDF copy"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("In de bijlage vindt u de PDF"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Vous trouverez en pièce jointe"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            System.Web.HttpUtility.HtmlEncode("Im Anhang finden Sie die PDF-Datei"),
            html,
            StringComparison.Ordinal);

        var providerAttachments = root.GetProperty("attachment").EnumerateArray().ToArray();
        Assert.Equal(2, providerAttachments.Length);
        Assert.Equal(attachments[0].FileName, providerAttachments[0].GetProperty("name").GetString());
        Assert.Equal(
            Convert.ToBase64String(attachments[0].Content),
            providerAttachments[0].GetProperty("content").GetString());
        Assert.Equal(attachments[1].FileName, providerAttachments[1].GetProperty("name").GetString());
    }

    [Fact]
    public async Task DeliveryEmailSkipsProviderWhenFinalDeliverabilityCheckFails()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var finalCheckCount = 0;

        var wasSent = await service.SendPersonalDataExportAsync(
            ParticipantEmail,
            [new EmailAttachment("PersonalDataExport.pdf", [1, 2, 3])],
            _ =>
            {
                finalCheckCount++;
                return Task.FromResult(false);
            },
            TestContext.Current.CancellationToken);

        Assert.False(wasSent);
        Assert.Equal(1, finalCheckCount);
        Assert.Null(handler.RequestBody);
    }

    [Fact]
    public async Task DeliveryEmailPropagatesCancellationDuringFinalDeliverabilityCheck()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        using var cancellationSource = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SendPersonalDataExportAsync(
                ParticipantEmail,
                [new EmailAttachment("PersonalDataExport.pdf", [1, 2, 3])],
                cancellationToken =>
                {
                    cancellationSource.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(true);
                },
                cancellationSource.Token));

        Assert.Null(handler.RequestBody);
    }

    [Fact]
    public async Task DeliveryEmailRejectsAnAttachmentBeyondProviderLimitsBeforeSending()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var oversizedAttachment = new EmailAttachment(
            "PersonalDataExport.pdf",
            new byte[PersonalDataExportPdfService.MaxPartBytes + 1]);

        await Assert.ThrowsAsync<PersonalDataExportSizeLimitException>(() =>
            service.SendPersonalDataExportAsync(
                ParticipantEmail,
                [oversizedAttachment],
                static _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));
        Assert.Null(handler.RequestBody);
    }

    [Fact]
    public void VerificationEmailTranslationsAreAvailableForEverySupportedLocale()
    {
        var translations = new TranslationService();
        var englishSubject = translations.GetEmailPersonalDataExportVerificationTranslations("en")["subject"];

        foreach (var locale in new[] { "en", "nl", "fr", "de" })
        {
            var localized = translations.GetEmailPersonalDataExportVerificationTranslations(locale);
            Assert.False(string.IsNullOrWhiteSpace(localized["subject"]));
            Assert.False(string.IsNullOrWhiteSpace(localized["confirmButton"]));
            Assert.Contains("{0}", localized["expiryNote"], StringComparison.Ordinal);
            if (locale != "en")
                Assert.NotEqual(englishSubject, localized["subject"]);
        }
    }

    [Fact]
    public void DeliveryEmailAndPdfTranslationsAreAvailableForEverySupportedLocale()
    {
        var translations = new TranslationService();
        var englishSubject = translations.GetEmailPersonalDataExportDeliveryTranslations("en")["subject"];
        var englishPdfTitle = translations.GetPdfPersonalDataExportTranslations("en")["title"];
        var englishPdfEventType =
            translations.GetPdfPersonalDataExportTranslations("en")["event.RefTestDetailsUpdated"];

        foreach (var locale in new[] { "en", "nl", "fr", "de" })
        {
            var email = translations.GetEmailPersonalDataExportDeliveryTranslations(locale);
            var pdf = translations.GetPdfPersonalDataExportTranslations(locale);

            Assert.False(string.IsNullOrWhiteSpace(email["subject"]));
            Assert.False(string.IsNullOrWhiteSpace(email["heading"]));
            Assert.False(string.IsNullOrWhiteSpace(email["body"]));
            Assert.False(string.IsNullOrWhiteSpace(pdf["title"]));
            Assert.False(string.IsNullOrWhiteSpace(pdf["events"]));
            Assert.False(string.IsNullOrWhiteSpace(pdf["event.RefTestDetailsUpdated"]));
            if (locale != "en")
            {
                Assert.NotEqual(englishSubject, email["subject"]);
                Assert.NotEqual(englishPdfTitle, pdf["title"]);
                Assert.NotEqual(englishPdfEventType, pdf["event.RefTestDetailsUpdated"]);
            }
        }
    }

    private static void AssertSharedMailboxGuidance(string html)
    {
        var text = System.Web.HttpUtility.HtmlDecode(html);
        foreach (var phrase in new[]
                 {
                     "privacy team listed in the privacy notice", "via de privacyverklaring",
                     "déclaration de confidentialité", "Datenschutzerklärung"
                 })
            Assert.Contains(phrase, text, StringComparison.Ordinal);
    }

    internal static EmailService CreateService(
        HttpClient client,
        ILogger<EmailService> logger,
        JobExecutionContext? jobExecution = null,
        EmailDestinationPolicy? destinations = null)
    {
        var emailConfiguration = new EmailConfiguration
        {
            BaseUrl = "https://app.example.org/",
            BrevoApiKey = "test-api-key",
            FromEmail = "noreply@example.org",
            FromName = "RefTest Management"
        };
        var templateService = new EmailTemplateService(new EmptyLogoService());

        return new EmailService(
            logger,
            emailConfiguration,
            destinations ?? EmailDestinationPolicy.Validate(emailConfiguration.BaseUrl, null,
                emailConfiguration.BrevoApiUrl, "https://app.example.org", null),
            LanguageConfiguration.CreateDefault(),
            new EmptyResultsPdfService(),
            templateService,
            new TranslationService(),
            client,
            jobExecution);
    }

    [Theory]
    [InlineData(12, 31, 23, "01-01-2027", "20270101_001523", "+01:00")]
    [InlineData(6, 30, 22, "01-07-2026", "20260701_001523", "+02:00")]
    public async Task ReportUsesOneBrusselsDateForTheSubjectBodyAndBothAttachments(
        int month, int day, int hour, string date, string stamp, string offset)
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var job = new JobExecutionContext { CurrentJobId = Guid.NewGuid() };
        var service = CreateService(client, NullLogger<EmailService>.Instance, job);
        var instant = new DateTimeOffset(2026, month, day, hour, 15, 23, TimeSpan.Zero);

        async Task<string?> SendAsync()
        {
            await service.SendReportEmailAsync(ParticipantEmail, [1], [2], instant, 1,
                TestContext.Current.CancellationToken);
            using var request = JsonDocument.Parse(handler.RequestBody!);
            var email = request.RootElement;
            Assert.Equal($"Referees Handball Belgium RefTest - Report - {date}", email.GetProperty("subject").GetString());
            var expected = $"{date} 00:15 Europe/Brussels (UTC{offset})";
            Assert.Contains(expected, email.GetProperty("htmlContent").GetString(), StringComparison.Ordinal);
            Assert.Contains(expected, email.GetProperty("textContent").GetString(), StringComparison.Ordinal);
            var files = email.GetProperty("attachment");
            Assert.Equal($"RefTest_Report_{stamp}.xlsx", files[0].GetProperty("name").GetString());
            Assert.Equal($"RefTest_Report_{stamp}.pdf", files[1].GetProperty("name").GetString());
            return email.GetProperty("headers").GetProperty("idempotencyKey").GetString();
        }

        var first = await SendAsync();
        Assert.True(Guid.TryParse(first, out _));
        Assert.Equal(first, await SendAsync());
    }

    [Fact]
    public async Task AJobSendCarriesAKeyThatIsStableAcrossRetriesAndDistinctPerRecipient()
    {
        var jobExecution = new JobExecutionContext { CurrentJobId = Guid.NewGuid() };

        async Task<string?> KeyFor(string recipient)
        {
            var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
            using var client = new HttpClient(handler);
            await CreateService(client, NullLogger<EmailService>.Instance, jobExecution)
                .SendRefTestInvitationAsync(Guid.NewGuid(), "Ada", recipient, new string('t', 32), 10, 30,
                    Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken);
            using var request = JsonDocument.Parse(handler.RequestBody!);
            return request.RootElement.GetProperty("headers").GetProperty("idempotencyKey").GetString();
        }

        var first = await KeyFor(ParticipantEmail);
        Assert.True(Guid.TryParse(first, out _));
        Assert.Equal(first, await KeyFor(ParticipantEmail));
        Assert.NotEqual(first, await KeyFor("someone.else@example.org"));

        jobExecution.CurrentJobId = null;
        var outsideJob = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var outsideClient = new HttpClient(outsideJob);
        await CreateService(outsideClient, NullLogger<EmailService>.Instance, jobExecution)
            .SendRefTestInvitationAsync(Guid.NewGuid(), "Ada", ParticipantEmail, new string('t', 32), 10, 30,
                Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken);
        using var outsideRequest = JsonDocument.Parse(outsideJob.RequestBody!);
        Assert.Equal(JsonValueKind.Null, outsideRequest.RootElement.GetProperty("headers").ValueKind);
    }

    [Theory]
    [InlineData("idempotencyKey already used")]
    [InlineData("Email for the idempotency key has already been processed")]
    public async Task ADuplicateKeyRejectionMeansAnEarlierAttemptAlreadySentTheEmail(string message)
    {
        var duplicate = JsonSerializer.Serialize(new { code = "duplicate_parameter", message = message + DiagnosticCapture.Marker });
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.BadRequest, duplicate);
        using var client = new HttpClient(handler);
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var inJob = CreateService(client, factory.CreateLogger<EmailService>(),
            new JobExecutionContext { CurrentJobId = Guid.NewGuid() });
        var outsideJob = CreateService(client, NullLogger<EmailService>.Instance);

        Assert.True(await inJob.SendRefTestInvitationAsync(Guid.NewGuid(), "Ada", ParticipantEmail,
            new string('t', 32), 10, 30, Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
        AssertSafeMail(capture, message);
        Assert.True(Assert.Single(capture.Entries).Rendered ==
            "Email was already handed to the provider by an earlier attempt of this job");
        Assert.False(await outsideJob.SendRefTestInvitationAsync(Guid.NewGuid(), "Ada", ParticipantEmail,
            new string('t', 32), 10, 30, Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("duplicate_parameter")]
    [InlineData("""{"code":"invalid_parameter","message":"duplicate_parameter"}""")]
    [InlineData("""{"code":"duplicate_parameter","message":"duplicate recipient"}""")]
    public async Task UnrelatedProviderRejectionsAreNotDeliveryReceipts(string error)
    {
        using var client = new HttpClient(new RecordingHttpMessageHandler(HttpStatusCode.BadRequest, error));
        var service = CreateService(client, NullLogger<EmailService>.Instance,
            new JobExecutionContext { CurrentJobId = Guid.NewGuid() });
        Assert.False(await service.SendRefTestInvitationAsync(Guid.NewGuid(), "Test", ParticipantEmail,
            new string('t', 32), 10, 30, Window, static _ => Task.FromResult(true), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResultsAndReportsAreSuppressedWhenTheFinalCheckFails()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var service = CreateService(client, NullLogger<EmailService>.Instance);
        var checks = 0;
        Task<bool> Withdrawn(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            checks++;
            return Task.FromResult(false);
        }

        Assert.False(await SendResultEmailAsync(service, Withdrawn));
        Assert.Equal(1, checks);
        Assert.False(await SendResultEmailAsync(service, Withdrawn, scoreOnly: true));
        Assert.Equal(2, checks);
        Assert.False(await service.SendReportEmailAsync(ParticipantEmail, [], [],
            new DateTimeOffset(2026, 10, 6, 23, 16, 0, TimeSpan.Zero), 1, TestContext.Current.CancellationToken, Withdrawn));
        Assert.Equal(3, checks);
        Assert.Null(handler.RequestBody);
    }

    internal static Task<bool> SendResultEmailAsync(IEmailService service,
        Func<CancellationToken, Task<bool>>? finalCheck = null, bool scoreOnly = false)
    {
        var policy = new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        finalCheck ??= static _ => Task.FromResult(true);
        if (scoreOnly)
            return service.SendRefTestScoreAsync(Guid.NewGuid(), "Test", ParticipantEmail, 8, 12, 10, 15, 80,
                TestContext.Current.CancellationToken, ScoringOutcome.Passed, policy, finalCheck);
        return service.SendRefTestResultsAsync(
            Guid.NewGuid(),
            "Ada Lovelace",
            ParticipantEmail,
            questionScore: 8,
            answerScore: 12,
            totalQuestions: 10,
            answerTotal: 15,
            percentage: 80,
            selectedAnswerIds: [],
            wrongQuestionIds: [],
            wrongAnswerIds: [],
            questionsWithCorrectAnswers: [],
            scheduleEmail: false,
            TestContext.Current.CancellationToken,
            ScoringOutcome.Passed,
            policy,
            finalCheck);
    }

    private static Task SendJobBackedEmailAsync(IEmailService service, string emailType)
    {
        var refTestItems = new List<(string FullName, string Email, RefTestWindow Window)>();
        var cancellationToken = TestContext.Current.CancellationToken;

        return emailType switch
        {
            "report" => service.SendReportEmailAsync(
                ParticipantEmail, [], [], new DateTimeOffset(2026, 10, 6, 23, 16, 0, TimeSpan.Zero), 1, cancellationToken),
            "approval-notification" => service.SendApprovalNotificationAsync(
                "Approver",
                ParticipantEmail,
                "Creator",
                "Season",
                refTestItems,
                "https://app.example.org",
                static _ => Task.FromResult(true),
                cancellationToken),
            "approval-decision" => service.SendApprovalDecisionAsync(
                "Creator",
                ParticipantEmail,
                "Approver",
                isApproved: true,
                rejectionReason: null,
                titleValue: "Season",
                refTestItems: refTestItems,
                finalDeliverabilityCheck: static _ => Task.FromResult(true),
                cancellationToken: cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(emailType), emailType, "Unknown job-backed email.")
        };
    }

    private sealed class EmptyResultsPdfService : IRefTestResultsPdfService
    {
        public Task<byte[]> GenerateRefTestResultsPdfAsync(
            string name,
            string language,
            int questionScore,
            int answerScore,
            int totalQuestions,
            int answerTotal,
            double percentage,
            List<string> selectedAnswerIds,
            List<string> wrongQuestionIds,
            List<string> wrongAnswerIds,
            List<Question> questionsWithCorrectAnswers,
            CancellationToken cancellationToken,
            ScoringOutcome outcome,
            ScoringPolicy? policy) => Task.FromResult<byte[]>([]);
    }

    private sealed class EmptyLogoService : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);

        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    }

    private sealed class RecordingHttpMessageHandler(
        HttpStatusCode statusCode,
        string? responseBody = null,
        Exception? exception = null) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (exception is not null)
                throw exception;

            var response = new HttpResponseMessage(statusCode);
            if (responseBody is not null)
                response.Content = new StringContent(responseBody);
            return response;
        }
    }

    private static void AssertMailFailure(DiagnosticCapture capture, string code, string operation,
        int? status, params string[] probes)
    {
        AssertSafeMail(capture, probes);
        var entry = Assert.Single(capture.Entries);
        Assert.Equal(93804, entry.Id.Id);
        Assert.True(Equals(code, entry.Fields["Code"]));
        Assert.True(Equals(operation, entry.Fields["Operation"]));
        Assert.True(Equals(status, entry.Fields["Status"]));
        Assert.True(Guid.TryParseExact(entry.Fields["Reference"] as string, "N", out _));
        Assert.False(entry.Fields.ContainsKey("responseBody"));
        Assert.False(entry.Rendered.Contains("Exception", StringComparison.Ordinal));
    }

    private static void AssertSafeMail(DiagnosticCapture capture, params string[] probes)
    {
        Assert.False(capture.Leaked);
        foreach (var entry in capture.Entries)
        {
            Assert.Null(entry.Exception);
            Assert.Empty(entry.Scopes);
            foreach (var text in entry.Fields.Keys.Concat(entry.Fields.Values.OfType<string>()).Append(entry.Rendered))
            {
                Assert.False(text.Contains(ParticipantEmail, StringComparison.OrdinalIgnoreCase));
                Assert.False(text.Contains(ParticipantEmail.Split('@')[1], StringComparison.OrdinalIgnoreCase));
                foreach (var probe in probes)
                    Assert.False(text.Contains(probe, StringComparison.Ordinal));
            }
        }
    }

    private sealed class FailingLogger : ILogger<EmailService>
    {
        public int Attempts { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Attempts++;
            throw new InvalidOperationException(DiagnosticCapture.Marker);
        }
    }
}
