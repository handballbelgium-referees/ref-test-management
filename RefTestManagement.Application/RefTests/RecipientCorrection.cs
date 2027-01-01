using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Transient staff feedback. A queued or carried invitation does not imply provider acceptance.</summary>
public enum RecipientCorrectionOutcome
{
    Unchanged, Revoked, Requested, Carried, AwaitingApproval, Ineligible, Reconciliation
}

public sealed record RecipientCorrectionResult(RefTest Attempt, RecipientCorrectionOutcome Outcome);

/// <summary>Stable public categories only. No indication which mailbox or workflow caused a conflict.</summary>
public sealed class RecipientCorrectionException(string code) : Exception(code)
{
    public const string Stale = "RECIPIENT_STALE";
    public const string Review = "RECIPIENT_REVIEW_REQUIRED";
    public const string Confirmation = "RECIPIENT_CONFIRMATION_REQUIRED";
    public const string Unavailable = "RECIPIENT_INVITATION_UNAVAILABLE";
    public const string Invalid = "RECIPIENT_INVALID";
    public string Code { get; } = code;
}

/// <summary>One staff decision, bound to the exact version the editor showed.</summary>
public sealed record RecipientCorrection(Guid Id, string FirstName, string LastName, string Email,
    long? ExpectedVersion, bool ConfirmSameParticipant, bool ResendInvitation)
{
    public override string ToString() => nameof(RecipientCorrection);

    /// <summary>Validate inside every transaction attempt before retiring anything.</summary>
    public bool Validate(RefTest attempt, DateTime now, TimeSpan validity)
    {
        if (attempt.Id != Id || ExpectedVersion != attempt.Version)
            throw new RecipientCorrectionException(RecipientCorrectionException.Stale);
        if (attempt.ExamSessionEntryId.HasValue || attempt.IsAnonymized ||
            attempt.Status is RefTestStatus.InProgress or RefTestStatus.Completed)
            throw new InvalidRefTestStatusException("Participant details are fixed for this RefTest.");
        if (string.IsNullOrWhiteSpace(FirstName) || string.IsNullOrWhiteSpace(LastName) ||
            FirstName.Any(char.IsControl) || LastName.Any(char.IsControl) ||
            FirstName.Length > 256 || LastName.Length > 256)
            throw new RecipientCorrectionException(RecipientCorrectionException.Invalid);

        bool changed;
        try
        {
            changed = attempt.ChangesMailbox(Email);
        }
        catch (ArgumentException)
        {
            throw new RecipientCorrectionException(RecipientCorrectionException.Invalid);
        }
        if (changed && !ConfirmSameParticipant)
            throw new RecipientCorrectionException(RecipientCorrectionException.Confirmation);
        if (changed && (attempt.StartedAt.HasValue || attempt.CompletedAt.HasValue))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);
        if (ResendInvitation)
        {
            if (!changed || !attempt.InvitationSentAt.HasValue || attempt.Status != RefTestStatus.Pending)
                throw new RecipientCorrectionException(RecipientCorrectionException.Unavailable);
            RefTestSchedulePolicy.EnsureCanInvite(attempt, now, validity);
        }
        return changed;
    }
}
