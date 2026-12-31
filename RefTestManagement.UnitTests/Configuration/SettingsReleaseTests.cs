using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.PublicationCompletionTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsReleaseTests
{
    [Fact]
    public async Task ReviewedChangeOnlyReachesFreshExamsAndNewDeliveryPlans()
    {
        await using var api = await ExamSessionMutationHost.StartAsync();
        var clock = api.Fixture;
        clock.Now = new DateTimeOffset(2031, 3, 5, 10, 0, 0, TimeSpan.Zero);
        var hosts = new SettingsHostStore(clock, SettingsBaseline.Default, clock);
        var store = new EfSettingsStore(clock, SettingsBaseline.Default, hosts);
        var startup = await store.ReadAsync(Cancellation);
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, Cancellation);
        clock.Now = clock.Now.AddSeconds(30);
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, Cancellation);
        var protector = new EphemeralDataProtectionProvider().CreateProtector(nameof(SettingsReleaseTests));
        var editor = new ChangeSettingsHandler(store, clock, "editor", _ => Task.FromResult(true),
            protector.Protect, protector.Unprotect, hosts.StatusAsync);
        var before = clock.Now.UtcDateTime;

        await CreateStandaloneAsync(api);
        await using var db = clock.CreateDbContext();
        var standalone = await db.RefTests.SingleAsync(Cancellation);
        standalone.AcceptPrivacyNotice("v1", before);
        standalone.Start("v1", before);
        await Handler(clock, settings: new EffectiveSettingsReader(store)).HandleAsync(
            standalone, [], "en", RefTestCompletionSource.Participant,
            Work(db, clock), Cancellation);

        // Accept two rows, fail the third, then lock the roster by starting one of the two.
        api.FailInvitation = 3;
        var original = await CreateSessionAsync(api, 3);
        Assert.Equal(2, original.GetProperty("accepted").GetInt32());
        var failed = original.GetProperty("rows")[2];
        Assert.Equal("INVITATION", failed.GetProperty("failure").GetString());
        var initial = await db.RefTests.Where(r => r.ExamSessionEntryId != null).ToListAsync(Cancellation);
        var running = initial[0];
        running.AcceptPrivacyNotice("v1", before);
        running.Start("v1", before);
        (await db.ExamSessions.SingleAsync(Cancellation)).LockRoster(before);
        await db.SaveChangesAsync(Cancellation);

        clock.Now = clock.Now.AddSeconds(15);
        SettingsChange[] changes =
        [
            new(SettingId.ExpirationIfNotStarted, new(Number: 172807)),
            new(SettingId.PassingPercentage, new(Number: 76)),
            new(SettingId.SessionScore, new(Mode: PublicationMode.Manual)),
            new(SettingId.SessionReview, new(Mode: PublicationMode.Manual)),
            new(SettingId.ScheduledDelayMinutes, new(Number: 25))
        ];
        var preview = await editor.PreviewAsync(0, changes, Cancellation);
        await editor.ApplyAsync(0, changes, preview.Confirmation, Cancellation);

        var retry = new
        {
            sessionId = original.GetProperty("sessionId").GetGuid(), requestId = Guid.NewGuid(),
            rows = new[] { new { entryId = failed.GetProperty("entryId").GetGuid(), expectedVersion = 1L,
                firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } }
        };
        using var recovered = await api.SubmitAsync("retryExamSessionEntries", retry, Permissions.RefTests.All);
        Assert.Equal(1, Receipt(recovered, "retryExamSessionEntries").GetProperty("accepted").GetInt32());

        // Completion loads the session's current concurrency guard and its frozen policy.
        await using var submission = clock.CreateDbContext();
        var active = await submission.RefTests.SingleAsync(r => r.Id == running.Id, Cancellation);
        await Handler(clock, settings: new EffectiveSettingsReader(store)).HandleAsync(
            active, [], "en", RefTestCompletionSource.Participant,
            Work(submission, clock), Cancellation);
        var fresh = await CreateSessionAsync(api, 1);
        var newEntry = fresh.GetProperty("rows")[0].GetProperty("entryId").GetGuid();
        await using var read = clock.CreateDbContext();
        var exams = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(5, exams.Count);
        var latest = Assert.Single(exams, r => r.ExamSessionEntryId == newEntry);
        Assert.Equal(clock.Now.UtcDateTime.AddSeconds(172807), latest.Schedule!.StartBeforeUtc);
        Assert.Equal(76, latest.ScoringPolicy!.Rules.PassingPercentage);
        Assert.Equal(new PublicationRules(PublicationMode.Manual, PublicationMode.Manual),
            latest.PublicationPolicy!.Rules);
        Assert.All(exams.Where(r => r != latest), attempt =>
        {
            Assert.Equal(before.AddSeconds(startup.Values.ValiditySeconds), attempt.Schedule!.StartBeforeUtc);
            Assert.Equal(startup.Values.Scoring, attempt.ScoringPolicy!.Rules);
            Assert.Equal(attempt.ExamSessionEntryId == null ? startup.Values.Standalone : startup.Values.Session,
                attempt.PublicationPolicy!.Rules);
        });
        Assert.Equal(2, exams.Count(r => r != latest && r.Status == RefTestStatus.Pending));
        var completed = Assert.Single(exams, r => r.Id == active.Id);
        Assert.True(completed.Passed);
        Assert.Equal(PublicationContent.Score, completed.PublicationState?.Content);
        var jobs = await read.Jobs.Where(j => j.JobType == JobType.ResultEmail).ToListAsync(Cancellation);
        Assert.Equal(2, jobs.Count);
        Assert.Equal(before, Assert.Single(jobs, j => j.RefTestId == standalone.Id).ExecuteAfter);
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(25), Assert.Single(jobs, j => j.RefTestId == active.Id).ExecuteAfter);
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ApplicationSettingsChanged", Cancellation));
    }

    private static async Task CreateStandaloneAsync(ExamSessionMutationHost api)
    {
        var input = new
        {
            title = new { name = "Individual" }, numberOfQuestions = 1, maxTimeInMinutes = 30,
            randomQuestionsForEachUser = false, sendAutomatedResults = true,
            users = new[] { new { firstName = Participant.FirstName, lastName = Participant.LastName,
                email = Participant.Email } }
        };
        using var response = await ExecuteGraphQlWithVariablesAsync(api.Client, """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
            }
            """, new { input }, Cancellation, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(response));
    }

    private static async Task<JsonElement> CreateSessionAsync(ExamSessionMutationHost api, int count)
    {
        var input = JsonSerializer.SerializeToNode(ExamSessionMutationHost.CreateInput(count))!.AsObject();
        input["sendAutomatedResults"] = true;
        using var response = await api.SubmitAsync("createExamSession", input, Permissions.RefTests.All);
        return Receipt(response, "createExamSession").Clone();
    }

    private static JsonElement Receipt(JsonDocument response, string name)
    {
        Assert.Empty(GraphQlErrors(response));
        return response.RootElement.GetProperty("data").GetProperty(name).GetProperty("examSessionReceipt");
    }
}
