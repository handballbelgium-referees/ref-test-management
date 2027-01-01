using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionMutationHost;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionMutationTests
{
    private const string CreateOperation = "createExamSession";
    private const string AddOperation = "addExamSessionEntries";
    private const string RetryOperation = "retryExamSessionEntries";

    [Fact]
    public async Task Closing_new_sittings_keeps_original_entries_and_automated_delivery_independent()
    {
        await using var host = await StartAsync();
        host.FailInvitation = 1;
        var input = CreateInput(2);
        using var created = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        var receipt = Receipt(created, CreateOperation);
        var sessionId = Id(receipt, "sessionId");
        var failed = Id(receipt.GetProperty("rows")[0], "entryId");
        host.Values = host.Values with
        {
            Features = host.Values.Features.With(SettingId.FeatureCreateSessions, false)
                .With(SettingId.FeatureNewAutoInvitations, false)
        };
        await ExpectErrorAsync(host, CreateOperation, CreateInput(), FeatureAccess.Disabled);
        using var replayed = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        Assert.True(Receipt(replayed, CreateOperation).GetProperty("replayed").GetBoolean());
        var add = new { sessionId, requestId = Guid.NewGuid(), expectedVersion = 1L,
            rows = new[] { ExamSessionMutationHost.Row() } };
        using var added = await host.SubmitAsync(AddOperation, add, Permissions.RefTests.All);
        Assert.Equal(1, Receipt(added, AddOperation).GetProperty("accepted").GetInt32());
        host.Values = host.Values with { Features = host.Values.Features.With(SettingId.FeatureAddSessionEntries, false) };
        await ExpectErrorAsync(host, AddOperation,
            add with { requestId = Guid.NewGuid(), expectedVersion = 2L, rows = new[] { ExamSessionMutationHost.Row() } },
            FeatureAccess.Disabled);
        using var replayAdd = await host.SubmitAsync(AddOperation, add, Permissions.RefTests.All);
        Assert.True(Receipt(replayAdd, AddOperation).GetProperty("replayed").GetBoolean());
        using var retry = await host.SubmitAsync(RetryOperation, RetryInput(sessionId, failed), Permissions.RefTests.All);
        Assert.Equal(1, Receipt(retry, RetryOperation).GetProperty("accepted").GetInt32());
        Assert.Equal(1, host.Draws);
        Assert.Equal(3, host.Published);
        await using var db = host.Fixture.CreateDbContext();
        Assert.Equal(3, await db.ExamSessionEntries.CountAsync(Cancellation));
        Assert.Equal(3, await db.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(3, await db.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Cancellation));
    }

    [Fact]
    public async Task Approval_proposals_and_their_optional_notices_have_separate_controls()
    {
        await using var host = await StartAsync();
        string[] grants = [Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession];
        host.Values = host.Values with { Features = host.Values.Features.With(SettingId.FeatureSubmitForApproval, false) };
        using var denied = await host.SubmitAsync(CreateOperation, CreateInput(), grants);
        Assert.Equal(FeatureAccess.Disabled, Assert.Single(GraphQlErrors(denied))
            .GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(0, host.Draws);
        await host.Fixture.AssertEmptyAsync();
        host.Values = host.Values with { Features = FeatureSelection.Defaults.With(SettingId.FeatureNotifyApprovers, false) };
        using var accepted = await host.SubmitAsync(CreateOperation, CreateInput(), grants);
        Assert.Equal(1, Receipt(accepted, CreateOperation).GetProperty("accepted").GetInt32());
        await using var db = host.Fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.PendingApproval, (await db.RefTests.SingleAsync(Cancellation)).Status);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public void Session_submissions_share_the_matcher_but_never_a_unit_of_work()
    {
        var services = new ServiceCollection().AddInfrastructureServices();
        Assert.Equal(ServiceLifetime.Singleton,
            Assert.Single(services, service => service.ServiceType == typeof(IExamSessionRetryMatcher)).Lifetime);
        Assert.Equal(ServiceLifetime.Transient,
            Assert.Single(services, service => service.ServiceType == typeof(IExamSessionUnitOfWork)).Lifetime);
    }

    [Fact]
    public async Task Schedule_is_validated_before_the_draw_and_replay_still_works_at_the_cutoff()
    {
        await using var host = await StartAsync();
        host.Fixture.Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero);
        var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        input["schedule"] = new JsonObject
        {
            ["mode"] = "SCHEDULED", ["timeZoneId"] = "Europe/Brussels",
            ["invitationAt"] = "2031-02-02T09:00:00+01:00", ["opensAt"] = "2031-02-11T09:00:00+01:00",
            ["startBefore"] = "2031-02-18T09:00:00+01:00"
        };
        input["scheduledAt"] = "2031-02-11T08:00:00Z";
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_SCHEDULE_INVALID");
        input.Remove("scheduledAt");
        input["schedule"]!["invitationAt"] = "2031-02-12T09:00:00+01:00";
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_SCHEDULE_INVALID");
        Assert.Equal(0, host.Draws);
        await host.Fixture.AssertEmptyAsync();

        input["schedule"]!["invitationAt"] = "2031-02-02T09:00:00+01:00";
        using var result = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        var receipt = Receipt(result, CreateOperation);
        var sessionId = Id(receipt, "sessionId");
        await using var read = host.Fixture.CreateDbContext();
        var expected = new RefTestSchedule(InvitationMode.Scheduled, host.Fixture.Now.AddDays(1).UtcDateTime,
            host.Fixture.Now.AddDays(10).UtcDateTime, host.Fixture.Now.AddDays(17).UtcDateTime, "Europe/Brussels");
        Assert.Equal(expected, (await read.ExamSessions.SingleAsync(Cancellation)).Settings.Schedule);
        Assert.Equal(expected, (await read.RefTests.SingleAsync(Cancellation)).Schedule);
        Assert.Equal(expected.InvitationAtUtc, (await read.Jobs.SingleAsync(Cancellation)).ExecuteAfter);

        host.Fixture.Now = expected.StartBeforeUtc;
        using var replayed = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        Assert.True(Receipt(replayed, CreateOperation).GetProperty("replayed").GetBoolean());
        await ExpectErrorAsync(host, AddOperation, new
        {
            sessionId, requestId = Guid.NewGuid(), expectedVersion = 1L, rows = new[] { ExamSessionMutationHost.Row() }
        }, "EXAM_SESSION_WINDOW_CLOSED");
        await host.Fixture.AssertSingleSubmissionAsync(1);
        Assert.Equal(1, host.Draws);
        Assert.Equal(1, host.Published);
    }

    [Fact]
    public async Task KnownFixedQuestionFailuresAreCorrectableButALostResponseStillReplaysTheExactDraw()
    {
        await using var host = await StartAsync();
        var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        input["selection"] = "FIXED";
        input["specificQuestionNumbers"] = new JsonArray("1,2", "3");
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_QUESTIONS_INVALID");
        Assert.Equal(0, host.Draws);

        input["specificQuestionNumbers"] = new JsonArray("02:3", "1.1");
        host.FixedIds = ["first"];
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_QUESTIONS_MISSING");
        host.FixedIds = ["aliased", "aliased"];
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_QUESTIONS_UNAVAILABLE");
        host.FailDraw = true;
        await ExpectErrorAsync(host, CreateOperation, input, "REFTEST_QUESTIONS_UNAVAILABLE");
        Assert.Equal(3, host.Draws);
        Assert.Equal(0, host.Published);
        await host.Fixture.AssertEmptyAsync();

        host.FailDraw = false;
        host.FixedIds = null;
        host.FailPublication = true;
        await ExpectErrorAsync(host, CreateOperation, input, "EXAM_SESSION_RETRYABLE");
        await host.Fixture.AssertSingleSubmissionAsync(1);
        host.FailDraw = true;
        host.FailPublication = false;
        using var replayed = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        Assert.True(Receipt(replayed, CreateOperation).GetProperty("replayed").GetBoolean());
        Assert.Equal(4, host.Draws);
        Assert.Equal(1, host.Published);
        await host.Fixture.AssertSingleSubmissionAsync(1);
        await using var read = host.Fixture.CreateDbContext();
        Assert.Equal(["fixed-02:3", "fixed-1.1"], (await read.RefTests.SingleAsync(Cancellation)).QuestionIds);
    }

    [Fact]
    public async Task Invalid_batches_and_duplicate_keys_are_rejected_before_draws_and_writes()
    {
        await using var host = await StartAsync();
        const string invalid = "EXAM_SESSION_INVALID";
        await ExpectErrorAsync(host, CreateOperation, CreateInput(0), invalid);
        await ExpectErrorAsync(host, CreateOperation, CreateInput(201), invalid);
        foreach (var (field, value) in new (string, JsonNode)[]
                 {
                     ("name", " "), ("name", new string('x', 257)), ("requestId", Guid.Empty),
                     ("numberOfQuestions", 201), ("numberOfQuestions", 0), ("maxTimeInMinutes", 0),
                     ("specificQuestionNumbers", new JsonArray("1", "2"))
                 })
        {
            var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
            input[field] = value;
            await ExpectErrorAsync(host, CreateOperation, input, invalid);
        }

        var fixedInput = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        fixedInput["selection"] = "FIXED";
        fixedInput["specificQuestionNumbers"] = new JsonArray("1", " 1 ");
        await ExpectErrorAsync(host, CreateOperation, fixedInput, invalid);
        fixedInput["specificQuestionNumbers"] = JsonSerializer.SerializeToNode(
            Enumerable.Range(1, 201).Select(i => i.ToString()));
        await ExpectErrorAsync(host, CreateOperation, fixedInput, invalid);

        var duplicate = JsonSerializer.SerializeToNode(CreateInput(2))!.AsObject();
        duplicate["rows"]![1]!["rowKey"] = duplicate["rows"]![0]!["rowKey"]!.DeepClone();
        await ExpectErrorAsync(host, CreateOperation, duplicate, invalid);
        var invalidEmail = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        invalidEmail["rows"]![0]!["email"] = "invalid";
        await ExpectErrorAsync(host, CreateOperation, invalidEmail, invalid);

        var sessionId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var rows = Enumerable.Range(0, 201).Select(_ => ExamSessionMutationHost.Row()).ToArray();
        await ExpectErrorAsync(host, AddOperation, new { sessionId, requestId, expectedVersion = 1L, rows }, invalid);
        var retryRows = rows.Select(_ => new
        {
            entryId = Guid.NewGuid(), expectedVersion = 1L,
            firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email
        }).ToArray();
        await ExpectErrorAsync(host, RetryOperation, new { sessionId, requestId, rows = retryRows }, invalid);
        await ExpectErrorAsync(host, AddOperation,
            new { sessionId, requestId, expectedVersion = 0L, rows = rows[..1] }, invalid);
        await ExpectErrorAsync(host, RetryOperation,
            new { sessionId, requestId, rows = new[] { retryRows[0] with { expectedVersion = 0L } } }, invalid);
        Assert.Equal(0, host.Draws);
        await host.Fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task Approval_staging_failure_returns_only_committed_failed_rows_and_never_queues_invitations()
    {
        await using var host = await StartAsync();
        host.FailApproval = true;
        using var result = await host.SubmitAsync(CreateOperation, CreateInput(2),
            Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession);
        var receipt = Receipt(result, CreateOperation);
        Assert.Equal(0, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(2, receipt.GetProperty("failed").GetInt32());
        Assert.All(receipt.GetProperty("rows").EnumerateArray(), row =>
            Assert.Equal("APPROVAL_NOTIFICATION", row.GetProperty("failure").GetString()));
        Assert.DoesNotContain(Participant.Email, result.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        await using var context = host.Fixture.CreateDbContext();
        Assert.Equal(2, await context.ExamSessionEntries.CountAsync(e => e.ProtectedMatch != null, Cancellation));
        Assert.False(await context.RefTests.AnyAsync(Cancellation));
        Assert.False(await context.Jobs.AnyAsync(Cancellation));
        Assert.Equal(0, host.Published);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unconfirmed_outcomes_reconcile_with_the_same_request_id_before_or_after_commit(bool afterCommit)
    {
        await using var host = await StartAsync();
        host.FailPublication = afterCommit;
        host.FailDraw = !afterCommit;
        var input = CreateInput();
        await ExpectErrorAsync(host, CreateOperation, input, "EXAM_SESSION_RETRYABLE");
        if (afterCommit)
            await host.Fixture.AssertSingleSubmissionAsync(1);
        else
            await host.Fixture.AssertEmptyAsync();

        host.FailDraw = host.FailPublication = false;
        using var result = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        var receipt = Receipt(result, CreateOperation);
        Assert.Equal(afterCommit, receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(1, host.Published);
        await host.Fixture.AssertSingleSubmissionAsync(1);
    }

    [Fact]
    public async Task Standalone_creation_still_issues_a_credential_that_can_be_exchanged_without_staff_access()
    {
        await using var host = await StartAsync();
        var input = new
        {
            title = new { name = "Title" },
            users = new[] { new { firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            sendAutomatedInvitations = true
        };
        const string create = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
            }
            """;
        using var result = await ExecuteGraphQlWithVariablesAsync(host.Client, create, new { input }, Cancellation,
            Permissions.RefTests.Create, Permissions.RefTests.Approve);
        Assert.Empty(GraphQlErrors(result));
        var batch = result.RootElement.GetProperty("data").GetProperty("createRefTests").GetProperty("createRefTestsResult");
        Assert.Equal(1, batch.GetProperty("successfullyCreated").GetInt32());
        Assert.Equal(0, batch.GetProperty("failed").GetInt32());
        await using var context = host.Fixture.CreateDbContext();
        var attempt = await context.RefTests.SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.Pending, attempt.Status);
        Assert.Null(attempt.ExamSessionEntryId);
        Assert.False(await context.ExamSessions.AnyAsync(Cancellation));
        Assert.NotNull(attempt.ProtectedInvitationToken);
        var invitation = host.InvitationProtection.Unprotect(attempt.ProtectedInvitationToken);
        attempt.AcceptPrivacyNotice("v1", host.Fixture.Now.UtcDateTime);
        await context.SaveChangesAsync(Cancellation);

        const string exchange = """
            mutation Exchange($input: CreateRefTestSessionInput!) {
              createRefTestSession(input: $input) { participantSessionDto { sessionToken } }
            }
            """;
        using var exchanged = await ExecuteGraphQlWithVariablesAsync(host.Client, exchange,
            new { input = new { token = invitation } }, Cancellation);
        Assert.Empty(GraphQlErrors(exchanged));
        var credential = exchanged.RootElement.GetProperty("data").GetProperty("createRefTestSession")
            .GetProperty("participantSessionDto").GetProperty("sessionToken").GetString();
        Assert.True(RefTestSessionTokenService.HasSessionTokenFormat(credential));
    }


    [Fact]
    public async Task Add_uses_the_original_draw_rejects_stale_input_and_replays_even_after_lock()
    {
        await using var host = await StartAsync();
        var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        input["selection"] = "FIXED";
        input["specificQuestionNumbers"] = new JsonArray(" 2 ", "1");
        using var created = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        var original = Receipt(created, CreateOperation);
        var sessionId = Id(original, "sessionId");
        var add = new { sessionId, requestId = Guid.NewGuid(), expectedVersion = 1L, rows = new[] { ExamSessionMutationHost.Row() } };
        using var result = await host.SubmitAsync(AddOperation, add, Permissions.RefTests.All);
        var added = Receipt(result, AddOperation);
        Assert.Equal(2, added.GetProperty("version").GetInt64());
        Assert.Equal(1, added.GetProperty("accepted").GetInt32());
        await ExpectErrorAsync(host, AddOperation, add with { requestId = Guid.NewGuid() }, "EXAM_SESSION_STALE");
        await ExpectErrorAsync(host, AddOperation, add with { rows = new[] { ExamSessionMutationHost.Row() } }, "EXAM_SESSION_STALE");

        await using var context = host.Fixture.CreateDbContext();
        var tests = await context.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, tests.Count);
        Assert.All(tests, test => Assert.Equal(["fixed-2", "fixed-1"], test.QuestionIds));
        var now = host.Fixture.Now.UtcDateTime;
        tests[0].AcceptPrivacyNotice("v1", now);
        tests[0].Start("v1", now);
        (await context.ExamSessions.SingleAsync(Cancellation)).LockRoster(now);
        await context.SaveChangesAsync(Cancellation);

        using var replayed = await host.SubmitAsync(AddOperation, add, Permissions.RefTests.All);
        var replay = Receipt(replayed, AddOperation);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(2, replay.GetProperty("version").GetInt64());
        Assert.Equal(added.GetProperty("rows").GetRawText(), replay.GetProperty("rows").GetRawText());
        await ExpectErrorAsync(host, AddOperation,
            add with { requestId = Guid.NewGuid(), expectedVersion = 3L, rows = new[] { ExamSessionMutationHost.Row() } },
            "EXAM_SESSION_LOCKED");
        Assert.Equal(2, await context.Jobs.CountAsync(Cancellation));
        Assert.Equal(2, await context.ExamSessionEntries.CountAsync(Cancellation));
        Assert.Equal(2, await context.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(1, host.Draws);
    }

    [Fact]
    public async Task Failed_middle_row_retries_only_the_original_entry_after_lock_and_keeps_its_row_key()
    {
        await using var host = await StartAsync();
        host.FailInvitation = 2;
        var input = JsonSerializer.SerializeToNode(CreateInput(3))!.AsObject();
        using var result = await host.SubmitAsync(CreateOperation, input, Permissions.RefTests.All);
        var receipt = Receipt(result, CreateOperation);
        var sessionId = Id(receipt, "sessionId");
        Assert.Equal(2, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(1, receipt.GetProperty("failed").GetInt32());
        var rows = receipt.GetProperty("rows");
        var failed = rows[1];
        Assert.Equal("INVITATION", failed.GetProperty("failure").GetString());
        Assert.Equal(input["rows"]![1]!["rowKey"]!.GetValue<Guid>(), Id(failed, "rowKey"));
        var entryId = Id(failed, "entryId");
        await using var context = host.Fixture.CreateDbContext();
        var original = await context.RefTests.FirstAsync(Cancellation);
        var now = host.Fixture.Now.UtcDateTime;
        original.AcceptPrivacyNotice("v1", now);
        original.Start("v1", now);
        (await context.ExamSessions.SingleAsync(Cancellation)).LockRoster(now);
        await context.SaveChangesAsync(Cancellation);

        await ExpectErrorAsync(host, RetryOperation, RetryInput(sessionId, Id(rows[0], "entryId")), "EXAM_SESSION_RETRY_UNAVAILABLE");
        await ExpectErrorAsync(host, RetryOperation, RetryInput(sessionId, Guid.NewGuid()), "EXAM_SESSION_RETRY_UNAVAILABLE");
        await ExpectErrorAsync(host, RetryOperation, RetryInput(sessionId, entryId, changed: true), "EXAM_SESSION_RETRY_UNAVAILABLE");
        var blocked = await context.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Id == entryId, Cancellation);
        Assert.Equal(1, blocked.RejectedMatchCount);
        Assert.NotNull(blocked.RetryBlockedUntilUtc);
        await ExpectErrorAsync(host, RetryOperation, RetryInput(sessionId, entryId, blocked.Version), "EXAM_SESSION_RETRY_UNAVAILABLE");
        Assert.Equal(2, await context.RefTests.CountAsync(Cancellation));
        host.Fixture.Now = host.Fixture.Now.AddMinutes(1);
        await ExpectErrorAsync(host, RetryOperation, RetryInput(sessionId, entryId), "EXAM_SESSION_STALE");

        // This organizer cannot approve. Retry must use the current authorization decision.
        var retry = RetryInput(sessionId, entryId, blocked.Version);
        using var recovered = await host.SubmitAsync(RetryOperation, retry, Permissions.RefTests.Create,
            Permissions.RefTests.RetryExamSessionEntries, Permissions.RefTests.ViewExamSession, Permissions.RefTests.ViewList);
        var accepted = Receipt(recovered, RetryOperation);
        Assert.Equal(1, accepted.GetProperty("accepted").GetInt32());
        var retried = Assert.Single(accepted.GetProperty("rows").EnumerateArray());
        Assert.Equal(entryId, Id(retried, "entryId"));
        Assert.Equal(Id(failed, "rowKey"), Id(retried, "rowKey"));
        Assert.Equal(JsonValueKind.Null, retried.GetProperty("failure").ValueKind);
        using var replayed = await host.SubmitAsync(RetryOperation, retry, Permissions.RefTests.All);
        Assert.True(Receipt(replayed, RetryOperation).GetProperty("replayed").GetBoolean());
        Assert.Equal(1, host.Draws);
        var attempts = await context.RefTests.AsNoTracking().ToListAsync(Cancellation);
        Assert.Equal(3, attempts.Count);
        Assert.Equal(RefTestStatus.PendingApproval, Assert.Single(attempts, t => t.ExamSessionEntryId == entryId).Status);
        Assert.Equal(RefTestStatus.InProgress, Assert.Single(attempts, t => t.Id == original.Id).Status);
        Assert.Equal(2, await context.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Cancellation));
        Assert.Equal(1, await context.Jobs.CountAsync(j => j.JobType == JobType.ApprovalNotificationEmail, Cancellation));
    }

    [Fact]
    public async Task Forged_cross_session_and_expired_retry_ids_share_the_unavailable_response()
    {
        await using var host = await StartAsync();
        host.FailInvitation = 1;
        using var result = await host.SubmitAsync(CreateOperation, CreateInput(), Permissions.RefTests.All);
        var failed = Receipt(result, CreateOperation);
        var entryId = Id(failed.GetProperty("rows")[0], "entryId");
        using var other = await host.SubmitAsync(CreateOperation, CreateInput(), Permissions.RefTests.All);
        var otherId = Id(Receipt(other, CreateOperation), "sessionId");
        await ExpectErrorAsync(host, RetryOperation, RetryInput(otherId, entryId), "EXAM_SESSION_RETRY_UNAVAILABLE");
        host.Fixture.Now = host.Fixture.Now.AddDays(7);
        await ExpectErrorAsync(host, RetryOperation, RetryInput(Id(failed, "sessionId"), entryId), "EXAM_SESSION_RETRY_UNAVAILABLE");
        await using var context = host.Fixture.CreateDbContext();
        Assert.Equal(2, await context.ExamSessionEntries.CountAsync(Cancellation));
        Assert.Equal(2, await context.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.NotEqual(entryId, (await context.RefTests.SingleAsync(Cancellation)).ExamSessionEntryId);
        Assert.Equal(1, await context.Jobs.CountAsync(Cancellation));
    }

    private static object RetryInput(Guid sessionId, Guid entryId, long version = 1, bool changed = false) => new
    {
        sessionId, requestId = Guid.NewGuid(),
        rows = new[] { new { entryId, expectedVersion = version,
            firstName = changed ? "Changed" : Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } }
    };

    private static async Task ExpectErrorAsync(ExamSessionMutationHost host, string operation, object input, string code)
    {
        using var response = await host.SubmitAsync(operation, input, Permissions.RefTests.All);
        var error = Assert.Single(GraphQlErrors(response));
        Assert.Equal(code, error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.DoesNotContain(Participant.Email, response.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("examSessionReceipt", response.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creation_and_replay_stage_only_the_authorized_jobs(bool canApprove)
    {
        await using var host = await StartAsync();
        string[] grants = canApprove
            ? [Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession, Permissions.RefTests.Approve]
            : [Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession];
        var input = CreateInput();
        using var created = await host.SubmitAsync("createExamSession", input, grants);
        var receipt = Receipt(created, "createExamSession");
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(0, receipt.GetProperty("failed").GetInt32());
        Assert.False(receipt.GetProperty("replayed").GetBoolean());
        Assert.DoesNotContain(Participant.Email, created.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        using var replayed = await host.SubmitAsync("createExamSession", input, grants);
        var replay = Receipt(replayed, "createExamSession");
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(receipt.GetProperty("rows").GetRawText(), replay.GetProperty("rows").GetRawText());
        Assert.Equal(1, host.Draws);
        Assert.Equal(1, host.Published);
        await host.Fixture.AssertSingleSubmissionAsync(1);
        await using var read = host.Fixture.CreateDbContext();
        var attempt = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(canApprove ? RefTestStatus.Pending : RefTestStatus.PendingApproval, attempt.Status);
        Assert.Equal(canApprove ? JobType.InvitationEmail : JobType.ApprovalNotificationEmail,
            (await read.Jobs.SingleAsync(Cancellation)).JobType);
        Assert.Equal(attempt.ExamSessionEntryId, Id(receipt.GetProperty("rows")[0], "entryId"));
    }

    private static Guid Id(JsonElement element, string property) => Guid.Parse(element.GetProperty(property).GetString()!);

    private static JsonElement Receipt(JsonDocument result, string operation)
    {
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt");
    }
}

/// <summary>Runs the API schema with the real SQLite unit of work, audit interceptor and job staging.</summary>
internal sealed class ExamSessionMutationHost : IAsyncDisposable, ILivePermissionVerifier
{
    private WebApplication _app = null!;
    private int _invitation;
    internal ExamSessionFixture Fixture { get; } = new();
    internal RefTestInvitationTokenProtection InvitationProtection { get; private set; } = null!;
    internal HashSet<string> Revoked { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HttpClient Client { get; private set; } = null!;
    internal int Draws { get; private set; }
    internal int Published { get; private set; }
    internal int FailInvitation { get; set; }
    internal bool FailApproval { get; set; }
    internal bool FailPublication { get; set; }
    internal bool FailDraw { get; set; }
    internal List<string>? FixedIds { get; set; }
    internal SettingsValues Values { get; set; } = SettingsBaseline.Default.Values;
    internal ScoreConfiguration Defaults
    {
        get => Values.ToScoreConfiguration();
        set => Values = Values with { Scoring = Rules(value) };
    }

    internal static ScoringRules Rules(ScoreConfiguration score) => new(score.PassingPercentage, score.Correct,
        score.InCorrect, score.NotAnswered, score.NegativeScore, score.PenalizeGuessingStrategy);

    internal static async Task<ExamSessionMutationHost> StartAsync()
    {
        var host = new ExamSessionMutationHost();
        host._app = await StartApiTestServerAsync(host.Fixture, host.Configure);
        host.Client = host._app.GetTestClient();
        host.Client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return host;
    }

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
        CancellationToken cancellationToken = default) => Task.FromResult(!Revoked.Contains(requiredPermission));

    private void Configure(IServiceCollection services)
    {
        var protection = new EphemeralDataProtectionProvider();
        InvitationProtection = new RefTestInvitationTokenProtection(protection);
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddExamSessionServices();
        services.AddSingleton<ILivePermissionVerifier>(this);
        services.AddSingleton<TimeProvider>(Fixture);
        services.AddSingleton(new RefTestExpirationConfiguration());
        // A fresh resolution simulates a different API replica after a settings change.
        services.AddTransient(_ => Defaults);
        services.AddScoped(_ => SettingsBaseline.Default with { Values = this.Values });
        services.AddScoped<ISettingsStore, EfSettingsStore>();
        services.AddScoped(sp => FeatureCreationTests.Access(sp.GetRequiredService<ISettingsStore>()));
        services.AddScoped<ISettingsReader, EffectiveSettingsReader>();
        services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(protection, Fixture));
        services.AddScoped(_ => Fixture.CreateDbContext());
        services.AddScoped<IJobEnqueueService>(sp =>
        {
            var jobs = new JobEnqueueService(sp.GetRequiredService<RefTestManagementContext>(),
                InvitationProtection, NullLogger<JobEnqueueService>.Instance, Fixture);
            var proxy = DispatchProxy.Create<IJobEnqueueService, RefTestAtomicMutationTests.JobEnqueueFailureProxy>();
            ((RefTestAtomicMutationTests.JobEnqueueFailureProxy)(object)proxy).Configure(jobs,
                FailApproval ? nameof(IJobEnqueueService.EnqueueApprovalNotificationAsync)
                    : nameof(IJobEnqueueService.EnqueueInvitationEmailAsync),
                _ => FailApproval || ++_invitation == FailInvitation);
            return proxy;
        });
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            Draws++;
            if (FailDraw)
                throw new InvalidOperationException("Injected draw failure.");
            return method switch
            {
                nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync) =>
                    Task.FromResult(Enumerable.Range(1, (int)args[0]!).Select(i => $"draw-{Draws}-{i}").ToList()),
                nameof(IIhfRulesQuestionsService.GetQuestionIdsByNumberAsync) =>
                    Task.FromResult(FixedIds ?? ((List<string>)args[0]!).Select(number => $"fixed-{number}").ToList()),
                _ => throw new NotSupportedException(method)
            };
        };
        services.AddSingleton(questions);
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (_, _) =>
        {
            Published++;
            return FailPublication ? Task.FromException(new InvalidOperationException("Injected publication failure."))
                : Task.CompletedTask;
        };
        services.AddSingleton(subscriptions);
    }

    internal static object Row() =>
        new { rowKey = Guid.NewGuid(), firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email };

    internal static object CreateInput(int count = 1) => new
    {
        requestId = Guid.NewGuid(), name = "Sitting", title = new { name = "Title" },
        numberOfQuestions = 2, maxTimeInMinutes = 30, selection = "SHARED_RANDOM",
        sendAutomatedInvitations = true, rows = Enumerable.Range(0, count).Select(_ => Row()).ToArray()
    };

    internal Task<JsonDocument> SubmitAsync(string operation, object input, params string[] permissions)
    {
        var inputType = char.ToUpperInvariant(operation[0]) + operation[1..] + "Input";
        var query = $$"""
            mutation Submit($input: {{inputType}}!) {
              {{operation}}(input: $input) {
                examSessionReceipt { sessionId version accepted failed replayed rows { rowKey entryId failure } }
              }
            }
            """;
        return ExecuteGraphQlWithVariablesAsync(Client, query, new { input }, Cancellation, permissions);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        Fixture.Dispose();
    }
}
