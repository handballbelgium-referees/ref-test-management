using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewDomainTests
{
    private static readonly DateTime Now = new(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheLookupBelongsToTheRequirementAndCannotBeChangedByACaller()
    {
        var key = new byte[32];
        var review = MailboxReviewRequirement.Raise(key, MailboxReviewReason.Dispute, Now);
        key[0]++;
        var exposed = review.EmailLookupKey;
        exposed[1]++;
        Assert.Equal(new byte[32], review.EmailLookupKey);
        Assert.NotEqual(Guid.Empty, review.Id);
        Assert.Throws<ArgumentException>(() =>
            MailboxReviewRequirement.Raise(new byte[31], MailboxReviewReason.Dispute, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MailboxReviewRequirement.Raise(key, (MailboxReviewReason)0, Now));
    }

    [Fact]
    public void OnlyAnExplicitReviewRenewsTheCalendarDeadline()
    {
        var review = MailboxReviewRequirement.Raise(new byte[32], MailboxReviewReason.ConflictingRecords, Now);
        var due = new DateTime(2029, 2, 28, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(review.IsDue(due.AddTicks(-1)));
        Assert.True(review.IsDue(due));
        Assert.True(review.Observe(MailboxReviewReason.ConfirmedSharing, due));
        Assert.True(review.Observe(MailboxReviewReason.Dispute, due));
        Assert.False(review.Observe(MailboxReviewReason.Dispute, due.AddDays(1)));
        Assert.False(review.Observe(MailboxReviewReason.ConflictingRecords, due.AddDays(1)));
        review.RecordInterruptionHandled(due.AddDays(1));
        Assert.Equal(MailboxReviewReason.Dispute, review.Reason);
        Assert.Equal(Now, review.RaisedAtUtc);
        Assert.Equal(due, review.ReviewDueAtUtc);
        Assert.True(review.IsDue(due.AddDays(1)));

        var reviewed = due.AddDays(2);
        Assert.True(review.Retain(reviewed));
        Assert.False(review.Retain(reviewed));
        Assert.False(review.Retain(due));
        Assert.Equal(reviewed.AddMonths(12), review.ReviewDueAtUtc);
        Assert.False(review.IsDue(reviewed));
        review.Clear(reviewed.AddDays(1));
        Assert.Equal(["MailboxReviewRaised", "MailboxReviewEscalated", "MailboxReviewEscalated",
            "MailboxReviewInterruptionHandled", "MailboxReviewRetained", "MailboxReviewCleared"],
            review.DomainEvents.Select(e => e.ActionName));
        Assert.All(review.DomainEvents, e => Assert.Null(e.GetChanges()));
    }

    [Fact]
    public void OnlyAnOutstandingVerifiedExportCanBeHeldAndItCanNeverDeliverAgain()
    {
        var challenge = Guid.NewGuid().ToString("N");
        var request = PersonalDataExportRequest.Create("fixture@example.invalid", challenge,
            "synthetic", Now, Now.AddHours(1));
        var reviewId = Guid.NewGuid();
        Assert.False(request.HoldForReview(reviewId, Now));
        Assert.True(request.TryConfirm(challenge, Now));
        Assert.True(request.TryStartPersonalDataExportDelivery(Now, TimeSpan.FromMinutes(1), false));
        Assert.True(request.HoldForReview(reviewId, Now));
        Assert.False(request.HoldForReview(Guid.NewGuid(), Now.AddSeconds(1)));
        Assert.Empty(request.Email);
        Assert.Null(request.KeyHash);
        Assert.Null(request.ProtectedDeliveryKey);
        Assert.Null(request.LastDeliveryAttemptAt);
        Assert.False(request.CanDeliverAt(Now));
        Assert.False(request.MarkPersonalDataExportDelivered(Now, 1));
        Assert.False(request.TryStartPersonalDataExportDelivery(Now, TimeSpan.FromMinutes(1), true));
        Assert.False(request.ClearForPrivacyErasure());
        Assert.Equal(reviewId, request.MailboxReviewRequirementId);
        Assert.Equal(Now, request.HeldAtUtc);
        Assert.False(request.MarkPrivatelyHandled(Now.AddTicks(-1)));
        Assert.True(request.MarkPrivatelyHandled(Now.AddHours(2)));
        Assert.False(request.MarkPrivatelyHandled(Now.AddHours(3)));
        Assert.Null(request.MailboxReviewRequirementId);
        Assert.Null(request.HeldAtUtc);
        Assert.Equal(Now.AddHours(2), request.PrivatelyHandledAtUtc);
        Assert.False(request.TryStartPersonalDataExportDelivery(Now.AddDays(1), TimeSpan.FromMinutes(1), true));
        Assert.False(request.TryConfirm(challenge, Now));
    }

    [Fact]
    public void ReturningAClaimForReviewDoesNotConsumeAnAttemptOrClaimSuccess()
    {
        var target = PrivacyWithdrawalBatchTarget.Create(Guid.NewGuid(), Guid.NewGuid(),
            PrivacyWithdrawalAuthority.Mailbox);
        Assert.True(target.TryStartAttempt(Now));
        Assert.True(target.MarkErasureStarted(Now));
        var reviewId = Guid.NewGuid();
        Assert.True(target.HoldForReview(reviewId, Now, returnCurrentAttempt: true));
        Assert.Equal(0, target.AttemptCount);
        Assert.False(target.TryStartAttempt(Now.AddDays(1)));
        Assert.False(target.RecordProcessingFailure(Now));
        Assert.False(target.MarkCompleted(Now));
        Assert.False(target.HoldForReview(Guid.NewGuid(), Now));
        Assert.Equal(reviewId, target.MailboxReviewRequirementId);
        Assert.True(target.MarkPrivatelyHandled(Now));
        Assert.False(target.AuthorizeSingleExam());
        Assert.False(target.MarkCompleted(Now));
        Assert.False(target.TryStartAttempt(Now.AddDays(1)));
        Assert.False(target.MarkPrivatelyHandled(Now));
        Assert.Equal(Now, target.PrivatelyHandledAtUtc);
        Assert.Null(target.MailboxReviewRequirementId);
        Assert.Null(target.HeldAtUtc);
        Assert.Null(target.CompletedAt);
    }

    [Fact]
    public void DirectAuthorityIsLimitedToOneTargetAndDoesNotResetRealFailures()
    {
        var batchId = Guid.NewGuid();
        var direct = PrivacyWithdrawalBatchTarget.Create(batchId, Guid.NewGuid());
        var other = PrivacyWithdrawalBatchTarget.Create(batchId, Guid.NewGuid(), PrivacyWithdrawalAuthority.Mailbox);
        Assert.Equal(PrivacyWithdrawalAuthority.UnknownLegacy, direct.Authority);
        Assert.True(direct.TryStartAttempt(Now));
        Assert.True(direct.RecordProcessingFailure(Now));
        var reviewId = Guid.NewGuid();
        Assert.True(direct.HoldForReview(reviewId, Now));
        Assert.True(other.HoldForReview(reviewId, Now));
        Assert.True(direct.AuthorizeSingleExam());
        Assert.False(direct.AuthorizeSingleExam());
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, direct.Authority);
        Assert.Null(direct.MailboxReviewRequirementId);
        Assert.Null(direct.HeldAtUtc);
        Assert.False(direct.HoldForReview(reviewId, Now));
        Assert.False(direct.TryStartAttempt(Now));
        Assert.Equal(1, direct.AttemptCount);
        Assert.True(direct.TryStartAttempt(Now.AddMinutes(1)));
        Assert.True(direct.MarkCompleted(Now.AddMinutes(1)));
        Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, other.Authority);
        Assert.Equal(reviewId, other.MailboxReviewRequirementId);
        Assert.False(other.TryStartAttempt(Now.AddDays(1)));
    }

    [Fact]
    public void PrivateDispositionNeverIncreasesTheAutomatedSuccessCount()
    {
        var batch = PrivacyWithdrawalBatch.Create(Now, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => batch.MarkCompleted(Now, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => batch.MarkCompleted(Now, 0, -1));
        Assert.True(batch.MarkCompleted(Now, 1, 1));
        var result = Assert.Single(batch.DomainEvents.OfType<PrivacyWithdrawalBatchCompletedEvent>());
        Assert.Equal(1, result.CompletedTargetCount);
        Assert.Equal(1, result.ExhaustedTargetCount);
        Assert.Equal(1, result.PrivatelyHandledTargetCount);
    }
}
