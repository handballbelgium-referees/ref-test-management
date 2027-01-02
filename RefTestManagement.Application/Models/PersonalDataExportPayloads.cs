namespace Handball.Belgium.RefTestManagement.Application.Models;

using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Privacy;

/// <summary>
/// Minimal outbox payload for sending a personal-data export verification email.
/// It intentionally carries no recipient address or verification key.
/// </summary>
public sealed record PersonalDataExportChallengeEmailPayload(Guid RequestId) : IJobPayload;

/// <summary>
/// Minimal payload for delivering a verified personal-data export. The address, locale, source
/// records, audit events, and generated PDF are all reloaded or built in memory by the handler.
/// </summary>
public sealed record PersonalDataExportDeliveryEmailPayload(Guid RequestId) : IJobPayload;

/// <summary>Participant-associated RefTest values selected for a personal-data export.</summary>
public sealed record PersonalDataExportRefTestData(
    Guid Id,
    string FirstName,
    string LastName,
    string Email,
    int NumberOfQuestions,
    int MaxTimeInMinutes,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    DateTime? ExpiredAt,
    int? QuestionScore,
    int? AnswerScore,
    int? AnswerTotal,
    double? Percentage,
    string? Language,
    string? PrivacyNoticeVersion,
    DateTime? PrivacyNoticeAcceptedAt,
    RefTestWindow Window,
    ScoringOutcome Outcome = ScoringOutcome.Ungraded,
    int? PassingPercentage = null,
    PublicationContent Published = PublicationContent.None,
    bool PriorResultWithheld = false)
{
    public bool NoticeHistoryWithheld { get; init; }
    public bool RequiresPrivacyFollowUp =>
        NoticeHistoryWithheld || PriorResultWithheld || CompletedAt.HasValue && Published != PublicationContent.FullReview;
}

/// <summary>Identifies a participant, system, or redacted actor in an exported audit event.</summary>
public enum PersonalDataExportActorKind
{
    Participant,
    VerifiedParticipant,
    System,
    Staff,
    Redacted,
    Other
}

/// <summary>Attributable notice proof, without the receipt or any replay and concurrency identifiers.</summary>
public sealed record PersonalDataExportNotice(
    string NoticeVersion, string Language, NoticePurpose Purpose, DateTime AcceptedAtUtc, DateTime? StartedAtUtc)
{
    public override string ToString() => nameof(PersonalDataExportNotice);
}

/// <summary>A retained audit event after export-specific third-party PII scrubbing.</summary>
public sealed record PersonalDataExportAuditEventData(
    string StreamId,
    long Version,
    string Type,
    DateTime Timestamp,
    PersonalDataExportActorKind ActorKind,
    string ActorName,
    string ActorEmail,
    string? Data,
    bool IsArchived,
    DateTime? RedactedAt)
{
    public PersonalDataExportNotice? Notice { get; init; }
}

/// <summary>One verified contact. Group numbers are local to this document and never identify stored groups.</summary>
public sealed record PersonalDataExportMembership(
    int GroupNumber,
    string FirstName,
    string LastName,
    string Email,
    DateTime ConfirmedAtUtc,
    DateTime ExpiresAtUtc,
    bool Expired)
{
    public override string ToString() => nameof(PersonalDataExportMembership);
}

/// <summary>
/// In-memory data passed to the export PDF renderer. It is never serialized into a job payload or
/// persisted by the export delivery flow.
/// </summary>
public sealed record PersonalDataExportDocumentData(
    string RecipientEmail,
    IReadOnlyList<PersonalDataExportRefTestData> RefTests,
    IReadOnlyList<PersonalDataExportAuditEventData> AuditEvents)
{
    public IReadOnlyList<PersonalDataExportMembership> Memberships { get; init; } = [];
}
