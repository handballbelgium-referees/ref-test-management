using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Privacy;

/// <summary>The edition and attempt state captured when the participant made the choice.</summary>
public sealed record PrivacyNoticeChoice(Guid AttemptId, long OfferedRevision, Guid EditionId,
    string NoticeVersion, string Language, NoticePurpose Purpose = NoticePurpose.Confirmation);

public sealed class PrivacyNoticeChangedException() : Exception("Please review the current privacy notice.");
public sealed class PrivacyNoticeUnavailableException() : Exception("The privacy notice is temporarily unavailable.");

public static class PrivacyNoticeDecision
{
    public static void CheckOffer(RefTest attempt, PrivacyNoticeChoice choice, PrivacyNoticeEdition current)
    {
        if (attempt.Id != choice.AttemptId || choice.OfferedRevision <= 0 ||
            choice.EditionId != current.Id || choice.NoticeVersion != current.NoticeVersion ||
            choice.Language is not ("en" or "nl" or "fr" or "de") || !Enum.IsDefined(choice.Purpose))
            throw new PrivacyNoticeChangedException();
    }

    /// <summary>A pending grant never crosses a reset, correction or change of publication.</summary>
    public static bool IsCurrent(RefTest attempt, RefTestNoticeEvidence? evidence, PrivacyNoticeEdition current) =>
        !attempt.IsAnonymized && attempt.Status == RefTestStatus.Pending &&
        evidence is { Purpose: NoticePurpose.Confirmation, StartedAtUtc: null, OfferedRevision: not null } &&
        evidence.RefTestId == attempt.Id && evidence.EditionId == current.Id &&
        attempt.PrivacyNoticeVersion == current.NoticeVersion &&
        attempt.PrivacyNoticeAcceptedAt == evidence.AcceptedAtUtc;

    public static bool CanReuse(RefTest attempt, PrivacyNoticeChoice choice, RefTestNoticeEvidence? evidence,
        PrivacyNoticeEdition current) =>
        IsCurrent(attempt, evidence, current) && evidence!.Language == choice.Language &&
        (attempt.Version == choice.OfferedRevision ||
            evidence.OfferedRevision == choice.OfferedRevision && attempt.Version == choice.OfferedRevision + 1);
}
