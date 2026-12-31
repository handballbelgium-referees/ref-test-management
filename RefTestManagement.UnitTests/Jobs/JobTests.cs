using Handball.Belgium.RefTestManagement.Domain.Jobs;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Covers the job state machine. The regression these tests exist for: cancelling a job clears
/// its payload, so any transition that returns a canceled job to <see cref="JobStatus.Pending"/>
/// produces a runnable job with nothing to deserialize — which broke <c>resetRefTest</c> and
/// <c>reviveRefTest</c> for every other RefTest in the table, not just the canceled one.
/// </summary>
public class JobTests
{
    private const int MaxAttempts = 3;

    [Fact]
    public void HoldPreservesDueDateAndDoesNotChargeAnAttempt()
    {
        var job = NewJob();
        var due = job.ExecuteAfter;
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        job.Hold(due.AddHours(1));
        Assert.Equal(due, job.ExecuteAfter);
        Assert.Equal(0, job.Attempts);
        Assert.Null(job.LockedUntil);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(JobDisposition.Held, job.Disposition);
        job.ResumeDelivery();
        Assert.Null(job.HeldUntil);
        Assert.Equal(JobDisposition.None, job.Disposition);
        Assert.Throws<InvalidOperationException>(() => Job.Create(JobType.RefTestExpiration, "{}").Hold(due));
    }

    [Theory]
    [InlineData(JobType.InvitationEmail)]
    [InlineData(JobType.ReportEmail)]
    [InlineData(JobType.ApprovalDecisionEmail)]
    [InlineData(JobType.ApprovalNotificationEmail)]
    public void RecipientBindingRequiresAClaimAndCannotBeReplaced(JobType type)
    {
        var job = Job.Create(type, "{}");
        Assert.Throws<InvalidOperationException>(() => job.ProtectRecipientKey("opaque-binding"));
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        Assert.Equal(JobDisposition.AwaitingDispatch, job.Disposition);
        job.ProtectRecipientKey("opaque-binding");
        Assert.Throws<InvalidOperationException>(() => job.ProtectRecipientKey("replacement"));
        job.Cancel("cancelled");
        Assert.Null(job.ProtectedRecipientKey);
    }

    [Fact]
    public void RepeatedHoldsOnlyRefundTheReclaimedAttempt()
    {
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        job.MarkAsFailed("retry", MaxAttempts);
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        Assert.Equal(2, job.Attempts);
        Assert.True(job.Reclaimed);
        job.Hold(job.ExecuteAfter.AddMinutes(1));
        job.Hold(job.ExecuteAfter.AddMinutes(2));
        Assert.Equal(1, job.Attempts);
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        Assert.False(job.Reclaimed);
    }

    [Theory]
    [InlineData(DispatchState.Uncertain)]
    [InlineData(DispatchState.Accepted)]
    public void ReservedSlotsCannotBeReusedAfterPossibleAcceptance(DispatchState terminal)
    {
        var now = DateTime.UtcNow;
        var receipt = MailDispatchReceipt.Create(Guid.NewGuid(), new string('A', 64), now);
        receipt.Transition(DispatchState.Reserved, now);
        receipt.Transition(terminal, now);
        Assert.Throws<InvalidOperationException>(() => receipt.Transition(DispatchState.Ready, now));
        Assert.Throws<InvalidOperationException>(() => receipt.Transition(DispatchState.Reserved, now));
    }

    private static Job NewJob() =>
        Job.Create(JobType.InvitationEmail, """{"refTestId":"00000000-0000-0000-0000-000000000001"}""");

    [Fact]
    public void Create_StartsPendingWithItsPayload()
    {
        var job = NewJob();

        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(0, job.Attempts);
        Assert.NotEmpty(job.Payload);
    }

    [Fact]
    public void Create_KeepsTheRefTestOnlyForPerRefTestJobs()
    {
        var refTestId = Guid.NewGuid();

        Assert.Equal(refTestId, Job.Create(JobType.ResultEmail, "{}", refTestId: refTestId).RefTestId);
        Assert.Null(NewJob().RefTestId);
        Assert.Throws<ArgumentException>(() => Job.Create(JobType.ReportEmail, "{}", refTestId: refTestId));
        Assert.Throws<ArgumentException>(() => Job.Create(JobType.InvitationEmail, "{}", refTestId: Guid.Empty));
    }

    [Fact]
    public void Cancel_MarksTheJobCancelledAndClearsThePayload()
    {
        var job = NewJob();

        job.Cancel("RefTest was deleted");

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(string.Empty, job.Payload);
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public void MarkAsFailed_AfterCancel_DoesNotReviveTheJob()
    {
        // The regression. A worker holding the job when it was cancelled fails afterwards; with
        // Attempts below the maximum the old code wrote Pending back over the cancellation.
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        job.Cancel("RefTest was deleted");

        job.MarkAsFailed("send failed", MaxAttempts);

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(string.Empty, job.Payload);
    }

    [Fact]
    public void MarkAsCompleted_AfterCancel_DoesNotOverwriteTheCancellation()
    {
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        job.Cancel("RefTest was deleted");

        job.MarkAsCompleted();

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal("RefTest was deleted", job.ErrorMessage);
    }

    [Fact]
    public void MarkAsCompleted_AfterPermanentFailure_DoesNotOverwriteTheFailure()
    {
        var job = NewJob();
        job.MarkAsPermanentlyFailed("bad payload");

        job.MarkAsCompleted();

        Assert.Equal(JobStatus.Failed, job.Status);
    }

    [Theory]
    [InlineData(JobStatus.Completed)]
    [InlineData(JobStatus.Failed)]
    [InlineData(JobStatus.Cancelled)]
    public void MarkAsProcessing_OnATerminalJob_Throws(JobStatus terminal)
    {
        var job = NewJob();
        switch (terminal)
        {
            case JobStatus.Completed: job.MarkAsCompleted(); break;
            case JobStatus.Failed: job.MarkAsPermanentlyFailed("bad payload"); break;
            case JobStatus.Cancelled: job.Cancel("RefTest was deleted"); break;
        }

        Assert.Throws<InvalidOperationException>(() => job.MarkAsProcessing(TimeSpan.FromMinutes(5)));
        Assert.Equal(terminal, job.Status);
    }

    [Fact]
    public void ACancelledJobIsNeverReadyToProcess()
    {
        var job = NewJob();
        job.Cancel("RefTest was deleted");
        job.MarkAsFailed("send failed", MaxAttempts);

        Assert.False(job.IsReadyToProcess());
    }

    [Fact]
    public void MarkAsFailed_RetriesUntilTheAttemptLimit_ThenStopsPermanently()
    {
        var job = NewJob();

        job.MarkAsFailed("first", MaxAttempts);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Null(job.CompletedAt);

        job.MarkAsFailed("second", MaxAttempts);
        Assert.Equal(JobStatus.Pending, job.Status);

        job.MarkAsFailed("third", MaxAttempts);
        Assert.Equal(JobStatus.Failed, job.Status);

        // Cleanup keys its retention window off CompletedAt, so a terminal job that leaves it
        // null is retained forever.
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public void MarkAsPermanentlyFailed_DoesNotWaitForTheAttemptLimit()
    {
        var job = NewJob();

        job.MarkAsPermanentlyFailed("payload could not be deserialized");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public void MarkAsPermanentlyFailed_AfterCancel_DoesNotReviveTheJob()
    {
        var job = NewJob();
        job.Cancel("RefTest was deleted");

        job.MarkAsPermanentlyFailed("payload could not be deserialized");

        Assert.Equal(JobStatus.Cancelled, job.Status);
    }

    [Fact]
    public void AProcessingJobWithALiveLockIsNotReclaimed()
    {
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));

        Assert.False(job.IsReadyToProcess());
    }

    [Fact]
    public void TheLockIsEvaluatedAtTheSuppliedTime()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var job = Job.Create(JobType.InvitationEmail, "{}", now: t0);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), t0);

        Assert.Equal(t0, job.CreatedAt);
        Assert.Equal(t0.AddMinutes(5), job.LockedUntil);
        Assert.False(job.IsReadyToProcess(t0.AddMinutes(5).AddTicks(-1)));
        Assert.True(job.IsReadyToProcess(t0.AddMinutes(5)));

        job.MarkAsCompleted(t0.AddMinutes(1));
        Assert.Equal(t0.AddMinutes(1), job.CompletedAt);
    }

    [Fact]
    public void AProcessingJobWithAnExpiredLockIsReclaimed()
    {
        // Nothing else recovers a job whose worker never reported back: cleanup only deletes
        // Completed/Failed/Cancelled rows.
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(-5));

        Assert.True(job.IsReadyToProcess());
    }

    [Fact]
    public void ReclaimingAStrandedJobSpendsAnAttempt()
    {
        // Otherwise a job that strands on every pass is reclaimed forever.
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(-5));
        Assert.Equal(0, job.Attempts);

        job.MarkAsProcessing(TimeSpan.FromMinutes(-5));

        Assert.Equal(1, job.Attempts);
    }

    [Fact]
    public void MarkAsCompleted_ClearsTheLockAndTheError()
    {
        var job = NewJob();
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        job.MarkAsFailed("transient", MaxAttempts);

        job.MarkAsCompleted();

        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Null(job.LockedUntil);
        Assert.Null(job.ErrorMessage);
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public void CancelledIsTheLastMemberOfJobStatus()
    {
        // JobStatus declares no explicit values, so EF persists it by ordinal. Inserting a
        // member anywhere but the end silently reinterprets every existing row.
        Assert.Equal(0, (int)JobStatus.Pending);
        Assert.Equal(1, (int)JobStatus.Processing);
        Assert.Equal(2, (int)JobStatus.Completed);
        Assert.Equal(3, (int)JobStatus.Failed);
        Assert.Equal(4, (int)JobStatus.Cancelled);
    }

    [Fact]
    public void AJobIsNotReadyBeforeItsScheduledTime()
    {
        var job = Job.Create(JobType.RefTestExpiration, "{}", DateTime.UtcNow.AddHours(1));

        Assert.False(job.IsReadyToProcess());
    }
}
