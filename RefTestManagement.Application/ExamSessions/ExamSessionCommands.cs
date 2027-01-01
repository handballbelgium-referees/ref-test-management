using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Application.ExamSessions;

/// <summary>Trusted server decision, resolved again on every submission, including a transport replay.</summary>
public sealed record ExamSessionOrganizer(string Name, string Email, bool RequiresApproval,
    bool CanOverrideScoring = false, bool CanOverridePublication = false);

public delegate Task<ExamSessionOrganizer> AuthorizeExamSessionAsync(
    ExamSessionOperation operation, CancellationToken cancellationToken);

public sealed record ExamSessionRow(Guid RowKey, RefTestParticipant Participant);
public sealed record ExamSessionRetryRow(Guid EntryId, long ExpectedVersion, RefTestParticipant Participant);

/// <summary>Caller-provided selection intent. Resolved IDs and approval decisions are never accepted as inputs.</summary>
public sealed record ExamSessionSetup(
    string Name, Guid? TitleId, string? TitleName, int NumberOfQuestions, int MaxTimeInMinutes,
    ExamQuestionSelection Selection, IReadOnlyList<string> SpecificQuestionNumbers,
    bool SendAutomatedInvitations, bool SendAutomatedResults, DateTime? ScheduledAt,
    RefTestScheduleRequest? Schedule = null, ScoringReview? Scoring = null, PublicationReview? Publication = null,
    string? ExpectedCreationMarker = null);

public sealed record CreateExamSessionCommand(Guid RequestId, ExamSessionSetup Setup, IReadOnlyList<ExamSessionRow> Rows,
    GroupRosterSelection? GroupRoster = null);

public sealed record AddExamSessionEntriesCommand(
    Guid SessionId, Guid RequestId, long ExpectedVersion, IReadOnlyList<ExamSessionRow> Rows);

public sealed record RetryExamSessionEntriesCommand(
    Guid SessionId, Guid RequestId, IReadOnlyList<ExamSessionRetryRow> Rows);
