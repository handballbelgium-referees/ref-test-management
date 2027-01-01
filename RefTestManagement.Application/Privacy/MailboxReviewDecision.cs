namespace Handball.Belgium.RefTestManagement.Application.Privacy;

/// <summary>Internal processing decision. Eligibility and authority are still specific to each operation.</summary>
public sealed record MailboxReviewDecision(bool HasRecords, bool HasRetry, bool Conflict, Guid? RequirementId)
{
    public bool RequiresReview => Conflict || RequirementId.HasValue;

    public override string ToString() => nameof(MailboxReviewDecision);
}
