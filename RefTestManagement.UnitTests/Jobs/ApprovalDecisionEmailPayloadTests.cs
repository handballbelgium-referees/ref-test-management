using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class ApprovalDecisionEmailPayloadTests
{
    [Fact]
    public void RedactRejectionReasonFor_ClearsReasonWhenGroupedPayloadContainsRefTest()
    {
        var refTestId = Guid.NewGuid();
        var otherRefTestId = Guid.NewGuid();
        var payload = NewPayload("free-text reason", refTestId, otherRefTestId);

        var redacted = payload.RedactRejectionReasonFor(refTestId);

        Assert.NotSame(payload, redacted);
        Assert.Null(redacted.RejectionReason);
        Assert.Equal(payload.RefTests, redacted.RefTests);
        Assert.Equal(payload.CreatorEmail, redacted.CreatorEmail);
    }

    [Fact]
    public void RedactRejectionReasonFor_LeavesUnrelatedPayloadUnchanged()
    {
        var payload = NewPayload("free-text reason", Guid.NewGuid());

        var redacted = payload.RedactRejectionReasonFor(Guid.NewGuid());

        Assert.Same(payload, redacted);
        Assert.Equal("free-text reason", redacted.RejectionReason);
    }

    [Fact]
    public async Task DecisionUsesCurrentRowsAndSuppressesWithdrawnOrSupersededRejections()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var created = new DateTime(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc);
        var title = RefTestTitle.Create("Season");
        RefTest Rejected(string email, string creator = "creator@example.org")
        {
            var attempt = RefTest.Create(title.Id, "Current", "Participant", email, 1, 30, ["q"],
                false, false, requiresApproval: true, creatorEmail: creator, now: created);
            attempt.Reject("free-text reason");
            return attempt;
        }

        var rejected = Rejected("current@example.org");
        var withdrawn = Rejected("withdrawn@example.org");
        var unrelated = Rejected("other@example.org", "another-creator@example.org");
        var payload = NewPayload("free-text reason", rejected.Id, withdrawn.Id, unrelated.Id, Guid.NewGuid());
        var job = Job.Create(JobType.ApprovalDecisionEmail, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        withdrawn.Anonymize(created.AddHours(1));
        context.AddRange(title, rejected, withdrawn, unrelated, job);
        await context.SaveChangesAsync(cancellationToken);

        var email = new ApprovalNotificationEmailJobHandlerTests.RecordingEmailService();
        var handler = new ApprovalDecisionEmailJobHandler(email, context,
            new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromDays(3) },
            NullLogger<ApprovalDecisionEmailJobHandler>.Instance,
            FeatureCreationTests.Access(), FeatureDeliveryTests.Receipts(database));
        await handler.HandleAsync(job, cancellationToken);

        Assert.Equal(payload.CreatorEmail, Assert.Single(email.Recipients));
        Assert.Null(email.RejectionReason);
        var item = Assert.Single(email.Rows);
        Assert.Equal(rejected.Email, item.Email);
        Assert.Equal(new RefTestWindow(created, created.AddDays(3), "UTC"), item.Window);

        var opens = created.AddDays(1);
        rejected.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null,
            opens, opens.AddHours(3), "Europe/Brussels"));
        rejected.Approve(opens.AddHours(1));
        await context.SaveChangesAsync(cancellationToken);

        await handler.HandleAsync(job, cancellationToken);
        Assert.Single(email.Recipients);

        var approved = NewPayload("unused", rejected.Id) with { IsApproved = true, RejectionReason = null };
        var decision = Job.Create(JobType.ApprovalDecisionEmail, JsonSerializer.Serialize(approved));
        decision.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(decision);
        await context.SaveChangesAsync(cancellationToken);
        await handler.HandleAsync(decision, cancellationToken);
        await handler.HandleAsync(decision, cancellationToken);
        Assert.Equal(2, email.Recipients.Count);
        Assert.Equal(new RefTestWindow(opens, opens.AddHours(3), "Europe/Brussels"), Assert.Single(email.Rows).Window);
    }

    private static ApprovalDecisionEmailPayload NewPayload(string reason, params Guid[] refTestIds) =>
        new(
            "Creator",
            "creator@example.org",
            "Approver",
            IsApproved: false,
            RejectionReason: reason,
            TitleValue: null,
            refTestIds.Select(id => new ApprovalNotificationRefTestItem(
                id,
                "First",
                "Last",
                "participant@example.org",
                ScheduledAt: null)).ToList());
}
