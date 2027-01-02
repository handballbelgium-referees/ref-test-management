using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

/// <summary>Exact historical times for display and audit before conversion to whole-second storage.</summary>
public sealed record LegacySchedule(InvitationMode Mode, DateTime OpensAtUtc, DateTime StartBeforeUtc)
{
    public DateTime? InvitationAtUtc => Mode == InvitationMode.AtOpening ? OpensAtUtc : null;
    public string TimeZoneId => "UTC";
}

/// <summary>
/// Who is completing a RefTest. The only thing this decides is whether the participant's time
/// limit is enforced.
/// </summary>
public enum RefTestCompletionSource
{
    /// <summary>
    /// The participant submitted the test themselves. The time limit is enforced.
    /// </summary>
    Participant,

    /// <summary>
    /// The expiration service auto-completing an overdue test with the answers already saved.
    /// It runs precisely because the deadline has passed, so enforcing the deadline here would
    /// make every overdue test permanently unfinishable.
    /// </summary>
    ExpirationService
}

public class RefTest : IHasDomainEvents, IHasParticipantIdentity
{
    /// <summary>Placeholder used to redact personal data in place — see <see cref="Anonymize"/>.</summary>
    private const string RedactedValue = "***";

    /// <summary>
    /// Length in characters of a generated invitation token. 32 hex characters is 128 bits of
    /// entropy, and matches the width of the value this used to produce
    /// (<c>Guid.NewGuid().ToString("N")</c>).
    /// </summary>
    private const int TokenLength = 32;

    private readonly List<IDomainEvent> _domainEvents = [];
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();
    private void RaiseDomainEvent(IDomainEvent e) => _domainEvents.Add(e);

    string? IHasParticipantIdentity.ParticipantName => FullName;
    string? IHasParticipantIdentity.ParticipantEmail => Email;

    private RefTest(
        Guid titleId,
        string firstName,
        string lastName,
        string email,
        int numberOfQuestions,
        int maxTimeInMinutes,
        IReadOnlyList<string> questionIds,
        bool sendInvitationsAutomatically,
        bool sendResultsAutomatically)
    {
        TitleId = titleId;
        FirstName = firstName;
        LastName = lastName;
        SetEmail(email);
        SendInvitationsAutomatically = sendInvitationsAutomatically;
        NumberOfQuestions = numberOfQuestions;
        MaxTimeInMinutes = maxTimeInMinutes;
        QuestionIds = questionIds ?? [];
        IssueToken();
        CreatedAt = DateTime.UtcNow;
        Status = RefTestStatus.Pending;
        SendResultsAutomatically = sendResultsAutomatically;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();

    /// <summary>
    /// Optimistic concurrency token. Incremented on every update by the infrastructure layer, so a
    /// save built from a stale read fails instead of silently overwriting someone else's edit.
    /// </summary>
    /// <remarks>
    /// A plain counter rather than a database-native token because the application supports SQL
    /// Server, PostgreSQL, MySQL and SQLite: <c>rowversion</c> is SQL Server only and <c>xmin</c>
    /// is PostgreSQL only, so a native token would mean four different mappings and four different
    /// migration shapes for one behaviour.
    ///
    /// Incrementing is safe against concurrent writers even though two of them may compute the
    /// same next value: EF compares the <em>original</em> value it loaded, so both would emit
    /// <c>WHERE Version = 5</c> and only one can match. It is preferred over a random token
    /// because it is half the width, orders naturally, and says something useful when read.
    /// </remarks>
    public long Version { get; private set; } = 1;

    public Guid TitleId { get; private set; }
    public RefTestTitle? Title { get; init; }

    /// <summary>Null for standalone and historical attempts. Sharing a title never establishes membership.</summary>
    public Guid? ExamSessionEntryId { get; private set; }

    internal void LinkExamSessionEntry(Guid entryId)
    {
        if (ExamSessionEntryId.HasValue || PublicationPolicy != null || IsAnonymized ||
            Status is not (RefTestStatus.Pending or RefTestStatus.PendingApproval))
            throw new InvalidOperationException("The attempt cannot be assigned to this roster entry.");

        ExamSessionEntryId = entryId;
    }

    public string FirstName { get; private set; }
    public string LastName { get; private set; }

    [NotMapped] public string FullName => $"{FirstName} {LastName}";

    public string Email { get; private set; } = string.Empty;
    /// <summary>
    /// Deterministic SHA-256 lookup key for the normalized email. This is derived, pseudonymous
    /// personal data, not anonymization or confidentiality, and is cleared during erasure.
    /// </summary>
    public byte[]? EmailLookupKey { get; private set; }

    /// <summary>The SHA-256 hash used to look up the invitation token.</summary>
    public string Token { get; private set; } = string.Empty;
    /// <summary>A protected copy used only while retrying invitation email delivery.</summary>
    public string? ProtectedInvitationToken { get; private set; }
    [NotMapped] public string? IssuedToken { get; private set; }
    public bool SendInvitationsAutomatically { get; private set; }
    public DateTime? InvitationSentAt { get; private set; }
    public int NumberOfQuestions { get; private set; }
    public int MaxTimeInMinutes { get; private set; }
    public IReadOnlyList<string> QuestionIds { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public DateTime? ExpiredAt { get; private set; }
    public RefTestStatus Status { get; private set; }
    public int? CurrentQuestionIndex { get; private set; }
    public int? QuestionScore { get; private set; }
    public int? AnswerScore { get; private set; }
    public int QuestionTotal => QuestionIds.Count;
    public int? AnswerTotal { get; private set; }
    public double? Percentage { get; private set; }
    public ScoringPolicy? ScoringPolicy { get; private set; }
    public bool? Passed { get; private set; }
    public Guid? CompletionId { get; private set; }

    public PublicationPolicy? PublicationPolicy { get; private set; }
    /// <summary>Same as CompletionId for new grades. Adopted historical grades retain a separate key.</summary>
    public Guid? PublicationKey { get; private set; }
    public DateTime? ScorePublishedAtUtc { get; private set; }
    public PublicationTrigger? ScorePublicationTrigger { get; private set; }
    public long? ScorePublicationCycle { get; private set; }
    public DateTime? ReviewPublishedAtUtc { get; private set; }
    public PublicationTrigger? ReviewPublicationTrigger { get; private set; }
    public long? ReviewPublicationCycle { get; private set; }
    /// <summary>Historical delivery evidence was ambiguous and needs staff reconciliation.</summary>
    public bool PublicationNeedsReview { get; private set; }

    [NotMapped]
    public PublicationState? PublicationState
    {
        get
        {
            if (Status != RefTestStatus.Completed || CompletedAt == null || PublicationKey is not { } key ||
                PublicationPolicy is not { } policy || policy.InSession != ExamSessionEntryId.HasValue ||
                (CompletionId == null && ScorePublicationTrigger != PublicationTrigger.Adoption))
                return null;

            var state = new PublicationState(key,
                ReadStamp(ScorePublishedAtUtc, ScorePublicationTrigger, ScorePublicationCycle),
                ReadStamp(ReviewPublishedAtUtc, ReviewPublicationTrigger, ReviewPublicationCycle));
            return state.IsValidFor(CompletionId ?? key, policy) ? state : null;
        }
    }

    // A partially populated stamp must fail validation rather than look like an unreleased item.
    private static PublicationStamp? ReadStamp(DateTime? atUtc, PublicationTrigger? trigger, long? cycle) =>
        atUtc == null && trigger == null && cycle == null ? null : new(atUtc ?? default, trigger ?? default, cycle);

    /// <summary>Freeze creation settings after linking the roster entry, if any.</summary>
    public void FreezePublication(PublicationPolicy policy)
    {
        RequireUnboundPublication(policy);
        if (Status is not (RefTestStatus.Pending or RefTestStatus.PendingApproval))
            throw new InvalidOperationException("Only a new attempt can freeze publication settings.");
        PublicationPolicy = policy;

        // The builder links successful roster rows after staging. Complete the pending creation
        // snapshot in this transaction without emitting a second audit event for the same action.
        if (_domainEvents.FirstOrDefault() is RefTestCreatedEvent created)
            _domainEvents[0] = created with { PublicationPolicy = policy };
    }

    /// <summary>Initialize a pre-upgrade attempt once without inventing a grade or completion ID.</summary>
    public void AdoptPublication(PublicationPolicy policy, PublicationState? state, bool needsReview)
    {
        RequireUnboundPublication(policy);
        if (Status == RefTestStatus.Completed)
        {
            if (CompletedAt == null || state?.Score?.Trigger != PublicationTrigger.Adoption ||
                !state.IsValidFor(CompletionId ?? state.CompletionKey, policy) ||
                state.Review is { Trigger: not PublicationTrigger.Adoption } || (needsReview && state.Review != null))
                throw new InvalidOperationException("Invalid historical publication state.");
            StorePublication(state);
        }
        else if (state != null || needsReview || CompletionId != null || CompletedAt != null ||
                 (!policy.InSession && policy.Origin != PublicationOrigin.Upgrade))
            throw new InvalidOperationException("Invalid publication settings for an unfinished attempt.");

        PublicationPolicy = policy;
        PublicationNeedsReview = needsReview;
        RaiseDomainEvent(new RefTestPublicationAdoptedEvent(policy, state?.Content ?? PublicationContent.None));
    }

    private void RequireUnboundPublication(PublicationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (IsAnonymized || policy.InSession != ExamSessionEntryId.HasValue || PublicationPolicy != null ||
            PublicationKey != null || HasPublicationData)
            throw new InvalidOperationException("This attempt cannot accept a publication policy.");
    }

    private bool HasPublicationData => PublicationNeedsReview ||
        ScorePublishedAtUtc != null || ScorePublicationTrigger != null || ScorePublicationCycle != null ||
        ReviewPublishedAtUtc != null || ReviewPublicationTrigger != null || ReviewPublicationCycle != null;

    /// <summary>Bind the current completion and append releases without replacing any published fact.</summary>
    public void ApplyPublication(PublicationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var current = PublicationState;
        if (IsAnonymized || Status != RefTestStatus.Completed || CompletedAt == null ||
            PublicationPolicy is not { } policy || policy.InSession != ExamSessionEntryId.HasValue ||
            (current == null && (PublicationKey != null || HasPublicationData)) ||
            !state.IsValidFor(CompletionId ?? current?.CompletionKey ?? Guid.Empty, policy) ||
            !PreservesRelease(current?.Score, state.Score) || !PreservesRelease(current?.Review, state.Review))
            throw new InvalidOperationException("Publication must preserve the current completion and its releases.");

        var score = current?.Score is null ? state.Score : null;
        var review = current?.Review is null ? state.Review : null;
        StorePublication(state);
        if ((review ?? score) is { } release)
            RaiseDomainEvent(new RefTestPublishedEvent(state.CompletionKey, score?.Trigger, review?.Trigger, release.Cycle)
                { OccurredAt = release.AtUtc });
    }

    private static bool PreservesRelease(PublicationStamp? prior, PublicationStamp? next) =>
        prior != null ? prior == next : next?.Trigger != PublicationTrigger.Adoption;

    private void StorePublication(PublicationState state)
    {
        PublicationKey = state.CompletionKey;
        ScorePublishedAtUtc = state.Score?.AtUtc;
        ScorePublicationTrigger = state.Score?.Trigger;
        ScorePublicationCycle = state.Score?.Cycle;
        ReviewPublishedAtUtc = state.Review?.AtUtc;
        ReviewPublicationTrigger = state.Review?.Trigger;
        ReviewPublicationCycle = state.Review?.Cycle;
    }

    /// <summary>Bind verified rules to an outstanding legacy attempt without rewriting its history.</summary>
    public void AdoptScoringPolicy(ScoringPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (IsAnonymized || ScoringPolicy != null || Status is RefTestStatus.Completed or RefTestStatus.InProgress)
            throw new InvalidOperationException("This attempt cannot adopt a scoring policy.");
        ScoringPolicy = policy;
        RaiseDomainEvent(new ScoringPolicyAdoptedEvent(policy));
    }

    public IReadOnlyList<string> SelectedAnswerIds { get; private set; } = [];
    public IReadOnlyList<string> WrongQuestionIds { get; private set; } = [];
    public IReadOnlyList<string> WrongAnswerIds { get; private set; } = [];
    public bool SendResultsAutomatically { get; private set; }
    public DateTime? ResultsSentAt { get; private set; }
    public string? Language { get; private set; }
    public string? PrivacyNoticeVersion { get; private set; }
    public DateTime? PrivacyNoticeAcceptedAt { get; private set; }

    public string? RejectionReason { get; private set; }

    /// <summary>
    /// True once this RefTest's personal data (name, email, token) has been redacted as part
    /// of privacy erasure. The record itself and its audit trail are kept for accountability.
    /// </summary>
    public bool IsAnonymized { get; private set; }

    public DateTime? AnonymizedAt { get; private set; }

    /// <summary>Name of the Auth0 user who created this RefTest.</summary>
    public string CreatorName { get; private set; } = string.Empty;

    /// <summary>Email of the Auth0 user who created this RefTest.</summary>
    public string CreatorEmail { get; private set; } = string.Empty;

    /// <summary>
    /// Opening instant. Historically this was also the invitation time. The existing column
    /// remains the source for list filtering and sorting, including older unscheduled rows.
    /// </summary>
    public DateTime? ScheduledAt { get; private set; }

    public DateTime? StartBeforeUtc { get; private set; }
    public DateTime? InvitationAtUtc { get; private set; }
    public InvitationMode? ScheduledInvitationMode { get; private set; }
    public string? ScheduleTimeZoneId { get; private set; }
    public long? ScheduleValiditySeconds { get; private set; }
    public long? ScheduleRevision { get; private set; }

    /// <summary>Legacy rows have no fixed schedule, even if they have an opening.</summary>
    [NotMapped]
    public RefTestSchedule? Schedule => StartBeforeUtc is { } cutoff
        ? new RefTestSchedule(ScheduledInvitationMode!.Value, InvitationAtUtc, ScheduledAt!.Value,
            cutoff, ScheduleTimeZoneId!, ScheduleValiditySeconds)
        : null;

    [NotMapped]
    public TimeSpan? Duration => CompletedAt.HasValue && StartedAt.HasValue
        ? CompletedAt.Value - StartedAt.Value
        : null;

    public static RefTest Create(
        Guid titleId,
        string firstName,
        string lastName,
        string email,
        int numberOfQuestions,
        int maxTimeInMinutes,
        IEnumerable<string> questionIds,
        bool sendInvitationAutomatically,
        bool sendResultsAutomatically,
        bool requiresApproval = false,
        DateTime? scheduledAt = null,
        string creatorName = "",
        string creatorEmail = "",
        DateTime? now = null,
        RefTestSchedule? schedule = null,
        ScoringPolicy? scoringPolicy = null)
    {
        if (string.IsNullOrWhiteSpace(firstName))
            throw new ArgumentException("First name is required", nameof(firstName));

        if (string.IsNullOrWhiteSpace(lastName))
            throw new ArgumentException("Last name is required", nameof(lastName));

        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Email is required", nameof(email));

        if (numberOfQuestions <= 0)
            throw new ArgumentException("Number of questions must be greater than 0", nameof(numberOfQuestions));

        if (maxTimeInMinutes <= 0)
            throw new ArgumentException("Max time must be greater than 0", nameof(maxTimeInMinutes));

        if (schedule is not null && (scheduledAt.HasValue ||
            sendInvitationAutomatically != (schedule.Mode != InvitationMode.Disabled)))
            throw new RefTestValidationException("Conflicting schedule or automatic invitation settings.");

        var refTest = new RefTest(titleId, firstName, lastName, email, numberOfQuestions, maxTimeInMinutes,
            [.. questionIds ?? []], sendInvitationAutomatically, sendResultsAutomatically)
        {
            Status = requiresApproval ? RefTestStatus.PendingApproval : RefTestStatus.Pending,
            ScheduledAt = scheduledAt,
            CreatorName = creatorName,
            CreatorEmail = creatorEmail,
            ScoringPolicy = scoringPolicy,
            CreatedAt = Clock(now)
        };

        if (schedule is not null)
            refTest.ReplaceSchedule(schedule);

        refTest.RaiseDomainEvent(new RefTestCreatedEvent(
            firstName, lastName, email,
            TitleId: titleId,
            numberOfQuestions, maxTimeInMinutes,
            sendInvitationAutomatically, sendResultsAutomatically,
            requiresApproval, scoringPolicy));

        return refTest;
    }

    /// <summary>
    /// Persist the complete snapshot without changing approval, participant credentials or progress.
    /// The delivery revision is independent of the optimistic concurrency version of the row.
    /// </summary>
    public void ReplaceSchedule(RefTestSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (IsAnonymized || Status is not (RefTestStatus.Pending or RefTestStatus.PendingApproval or RefTestStatus.Rejected))
            throw new InvalidRefTestStatusException("Only an unstarted RefTest can be rescheduled.");

        if (Schedule?.HasSameTiming(schedule) != true)
            ScheduleRevision = checked((ScheduleRevision ?? 0) + 1);
        ScheduledAt = schedule.OpensAtUtc;
        StartBeforeUtc = schedule.StartBeforeUtc;
        InvitationAtUtc = schedule.InvitationAtUtc;
        ScheduledInvitationMode = schedule.Mode;
        ScheduleTimeZoneId = schedule.TimeZoneId;
        ScheduleValiditySeconds = schedule.ValiditySeconds;
        SendInvitationsAutomatically = schedule.Mode != InvitationMode.Disabled;
    }

    /// <summary>
    /// Record an explicit staff edit, including the original effective window of a legacy attempt.
    /// The audit interceptor attributes the event to the current staff principal at commit.
    /// </summary>
    public void ChangeSchedule(RefTestSchedule previous, RefTestSchedule replacement, DateTime nowUtc,
        bool isOverride = false, LegacySchedule? legacy = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ReplaceSchedule(replacement);
        if (previous != replacement || legacy != null)
            RaiseDomainEvent(new RefTestScheduleChangedEvent(previous, replacement, ScheduleRevision!.Value, isOverride, legacy)
                { OccurredAt = nowUtc });
    }

    public void Approve(DateTime? now = null)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot approve a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.PendingApproval && Status != RefTestStatus.Rejected)
            throw new InvalidRefTestStatusException(
                "Only RefTests in PendingApproval or Rejected status can be approved");

        var at = Clock(now);
        if (at >= StartBeforeUtc)
            throw new RefTestExpiredException();
        Status = RefTestStatus.Pending;
        CreatedAt = at;
        RejectionReason = null;
        // ScheduledAt is preserved as set by the creator
        RaiseDomainEvent(new RefTestApprovedEvent());
    }

    public void Reject(string reason)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot reject a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.PendingApproval)
            throw new InvalidRefTestStatusException(
                "Only RefTests in PendingApproval status can be rejected");

        if (string.IsNullOrWhiteSpace(reason))
            throw new RefTestValidationException("Rejection reason is required");

        Status = RefTestStatus.Rejected;
        RejectionReason = reason;
        RaiseDomainEvent(new RefTestRejectedEvent(reason));
    }

    public void SendInvitation(DateTime? now = null)
    {
        InvitationSentAt = Clock(now);
        ProtectedInvitationToken = null;
        RaiseDomainEvent(new RefTestInvitationSentEvent());
    }

    public void StoreProtectedInvitationToken(string protectedToken)
    {
        if (string.IsNullOrWhiteSpace(protectedToken))
            throw new ArgumentException("A protected invitation token is required.", nameof(protectedToken));

        ProtectedInvitationToken = protectedToken;
    }

    /// <summary>A credential must not reveal approval or withdrawal state to its holder.</summary>
    public void EnsureParticipantAccess()
    {
        if (IsAnonymized || Status is RefTestStatus.PendingApproval or RefTestStatus.Rejected)
            throw new RefTestNotFoundException();
    }

    public void AcceptPrivacyNotice(string noticeVersion, DateTime? now = null, string? language = null)
    {
        EnsureParticipantAccess();
        if (string.IsNullOrWhiteSpace(noticeVersion))
            throw new RefTestValidationException("Privacy notice version is required");

        if (Status != RefTestStatus.Pending)
            throw new RefTestValidationException("Only a pending attempt can accept a notice for start.");

        PrivacyNoticeVersion = noticeVersion;
        PrivacyNoticeAcceptedAt = Clock(now);
        RaiseDomainEvent(new RefTestPrivacyNoticeAcceptedEvent(noticeVersion, language)
            { OccurredAt = PrivacyNoticeAcceptedAt.Value });
    }

    /// <summary>A later acknowledgement never changes the acceptance for this attempt.</summary>
    public void AcknowledgePrivacyNotice(string noticeVersion, string language, DateTime now)
    {
        EnsureParticipantAccess();
        if (Status is not (RefTestStatus.InProgress or RefTestStatus.Completed) ||
            !StartedAt.HasValue || !PrivacyNoticeAcceptedAt.HasValue || PrivacyNoticeVersion == noticeVersion ||
            string.IsNullOrWhiteSpace(noticeVersion) || language is not ("en" or "nl" or "fr" or "de"))
            throw new RefTestValidationException("A later notice requires an existing start.");

        RaiseDomainEvent(new RefTestPrivacyNoticeAcknowledgedEvent(noticeVersion, language) { OccurredAt = now });
    }

    private void ClearCurrentNotice()
    {
        // Historical start evidence is retained separately. Even a reset with the same link
        // requires a deliberate new confirmation.
        PrivacyNoticeVersion = null;
        PrivacyNoticeAcceptedAt = null;
    }

    public void Start(string requiredPrivacyNoticeVersion, DateTime? now = null, TimeSpan? expirationIfNotStarted = null)
    {
        var at = Clock(now);
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot start a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.Pending)
            throw new InvalidRefTestStatusException("RefTest can only be started from Pending status");

        var opening = ScheduledAt ?? CreatedAt;
        if (opening > at)
            throw new RefTestValidationException(
                $"This ref test is not yet available. It can be started from {opening:yyyy-MM-dd HH:mm} UTC");

        if (expirationIfNotStarted is { } validity ? IsExpired(validity, at) : at >= StartBeforeUtc)
            throw new RefTestExpiredException();

        if (PrivacyNoticeVersion != requiredPrivacyNoticeVersion || !PrivacyNoticeAcceptedAt.HasValue)
            throw new RefTestValidationException("The current privacy notice must be accepted before starting");

        Status = RefTestStatus.InProgress;
        StartedAt = at;
        CurrentQuestionIndex = 0;

        RaiseDomainEvent(new RefTestStartedEvent(FirstName, LastName, Email));
    }

    public void SaveProgress(int currentQuestionIndex, IEnumerable<string> selectedAnswerIds, string? language = null,
        DateTime? now = null)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot save progress for a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.InProgress)
            throw new InvalidRefTestStatusException("Can only save progress for in-progress RefTests");

        if (currentQuestionIndex < 0 || currentQuestionIndex > QuestionIds.Count)
            throw new RefTestValidationException("The question index is outside this RefTest.");

        if (HasPassedDeadline(now))
            throw new InvalidRefTestStatusException("The time limit for this RefTest has passed");

        CurrentQuestionIndex = currentQuestionIndex;
        SelectedAnswerIds = [.. selectedAnswerIds ?? []];
        Language = language;
    }

    public void Complete(int questionScore, int answerScore, int answerTotal, double percentage,
        IEnumerable<string> selectedAnswerIds, IEnumerable<string> wrongQuestionIds, IEnumerable<string> wrongAnswerIds,
        string? language = null,
        RefTestCompletionSource source = RefTestCompletionSource.Participant,
        DateTime? now = null)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot complete a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.InProgress)
            throw new InvalidRefTestStatusException("Can only complete in-progress RefTests");

        if (source == RefTestCompletionSource.Participant && HasPassedDeadline(now))
            throw new InvalidRefTestStatusException("The time limit for this RefTest has passed");

        if (PublicationKey.HasValue || HasPublicationData)
            throw new InvalidRefTestStatusException("The RefTest already has a publication history.");

        // Legacy imports have no snapshot. Live completion requires one before contacting IHF.
        // Validate the points before mutating anything so an integration failure remains retryable.
        if (ScoringPolicy is { } policy)
        {
            var grade = policy.Grade(answerScore, answerTotal);
            percentage = grade.Percentage;
            Passed = grade.Passed;
            CompletionId = Guid.NewGuid();
            if (PublicationPolicy is not null)
                PublicationKey = CompletionId;
        }

        Status = RefTestStatus.Completed;
        CompletedAt = Clock(now);
        QuestionScore = questionScore;
        AnswerScore = answerScore;
        AnswerTotal = answerTotal;
        Percentage = percentage;
        SelectedAnswerIds = [.. selectedAnswerIds];
        WrongQuestionIds = [.. wrongQuestionIds];
        WrongAnswerIds = [.. wrongAnswerIds];
        Language = language;

        RaiseDomainEvent(new RefTestCompletedEvent(
            questionScore, answerScore, answerTotal, percentage,
            FirstName, LastName, Email, Passed, ScoringPolicy));
    }

    public void SendResults(DateTime? now = null)
    {
        ResultsSentAt = Clock(now);
        RaiseDomainEvent(new RefTestResultsSentEvent());
    }

    public void Expire(DateTime? now = null)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot expire a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.Pending)
            throw new InvalidRefTestStatusException("Only pending RefTests can be marked as expired");

        Status = RefTestStatus.Expired;
        ExpiredAt = Clock(now);
        RaiseDomainEvent(new RefTestExpiredEvent());
    }

    /// <summary>Window and status eligibility only. Starting still requires valid credentials and consent.</summary>
    public bool CanStartAt(DateTime now, TimeSpan expirationIfNotStarted) =>
        !IsAnonymized && Status == RefTestStatus.Pending && (ScheduledAt ?? CreatedAt) <= now
        && !IsExpired(expirationIfNotStarted, now);

    public bool IsExpired(TimeSpan expirationIfNotStarted, DateTime? now = null)
    {
        if (IsAnonymized)
            return false;
        var at = Clock(now);

        return Status switch
        {
            RefTestStatus.InProgress when StartedAt.HasValue =>
                RefTestExpirationRules.IsInProgressDue(StartedAt.Value, MaxTimeInMinutes, at),
            RefTestStatus.Pending =>
                RefTestExpirationRules.IsPendingDue(CreatedAt, expirationIfNotStarted, at, ScheduledAt, StartBeforeUtc),
            _ => false
        };
    }

    #region Update Methods

    /// <summary>Compare mailboxes using the same identity rule as privacy challenges and lookups.</summary>
    public bool ChangesMailbox(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var address = email.Trim();
        if (address.Length > 256 || email.Any(char.IsControl) || address.Any(char.IsWhiteSpace)
            || !new EmailAddressAttribute().IsValid(address))
            throw new ArgumentException("Invalid email address.", nameof(email));
        // Validate UTF-16 without folding distinct mailbox spellings into one.
        _ = address.IsNormalized();
        return !string.Equals(PrivacyWithdrawalChallenge.NormalizeEmail(Email),
            PrivacyWithdrawalChallenge.NormalizeEmail(address), StringComparison.Ordinal);
    }

    public void UpdateBasicDetails(string firstName, string lastName, string email)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot update details for a RefTest whose consent has been withdrawn");

        if (ExamSessionEntryId.HasValue)
            throw new InvalidRefTestStatusException("Participant details are fixed for an exam session.");
        if (!CanUpdateBasicDetails())
            throw new InvalidRefTestStatusException(
                "Cannot update participant details for in-progress or completed tests");

        if (string.IsNullOrWhiteSpace(firstName))
            throw new ArgumentException("First name is required", nameof(firstName));
        if (string.IsNullOrWhiteSpace(lastName))
            throw new ArgumentException("Last name is required", nameof(lastName));
        var changed = ChangesMailbox(email);
        if (changed && (StartedAt.HasValue || CompletedAt.HasValue))
            throw new InvalidRefTestStatusException("Cannot correct the recipient after the test has started.");
        if (!changed && firstName == FirstName && lastName == LastName)
            return;

        var oldFirstName = FirstName;
        var oldLastName = LastName;
        var oldEmail = Email;

        FirstName = firstName;
        LastName = lastName;
        if (changed)
            SetEmail(email.Trim());

        RaiseDomainEvent(new RefTestDetailsUpdatedEvent(
            oldFirstName, firstName,
            oldLastName, lastName,
            oldEmail, Email));

        if (!changed) return;

        // A corrected address always ends the previous access grant, even when no mail is requested.
        // Keep historical acceptance in the audit stream and require fresh acceptance on the new link.
        IssueToken();
        InvitationSentAt = null;
        ClearCurrentNotice();
        RaiseDomainEvent(new RefTestTokenRegeneratedEvent());
    }

    public void UpdateTestConfiguration(
        Guid titleId,
        int numberOfQuestions,
        int maxTimeInMinutes,
        IEnumerable<string> questionIds)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot update configuration for a RefTest whose consent has been withdrawn");

        if (!CanUpdateTestConfiguration())
            throw new InvalidRefTestStatusException(
                "Cannot update test configuration for in-progress or completed tests");

        if (numberOfQuestions <= 0)
            throw new ArgumentException("Number of questions must be greater than 0", nameof(numberOfQuestions));
        if (maxTimeInMinutes <= 0)
            throw new ArgumentException("Max time must be greater than 0", nameof(maxTimeInMinutes));

        var oldNumberOfQuestions = NumberOfQuestions;
        var oldMaxTimeInMinutes = MaxTimeInMinutes;
        var oldTitleId = TitleId;
        var oldQuestionPoolCount = QuestionIds.Count;

        TitleId = titleId;
        NumberOfQuestions = numberOfQuestions;
        MaxTimeInMinutes = maxTimeInMinutes;
        QuestionIds = [.. questionIds ?? []];

        RaiseDomainEvent(new RefTestConfigurationUpdatedEvent(
            OldTitleId: oldTitleId,
            NewTitleId: titleId,
            oldNumberOfQuestions, numberOfQuestions,
            oldMaxTimeInMinutes, maxTimeInMinutes,
            oldQuestionPoolCount, QuestionIds.Count));
    }

    public void ExtendTime(int additionalMinutes)
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot extend time for a RefTest whose consent has been withdrawn");

        if (!CanExtendTime())
            throw new InvalidRefTestStatusException("Can only extend time for in-progress tests");

        if (additionalMinutes <= 0)
            throw new ArgumentException("Additional minutes must be greater than 0", nameof(additionalMinutes));

        var oldMax = MaxTimeInMinutes;
        MaxTimeInMinutes += additionalMinutes;
        RaiseDomainEvent(new RefTestTimeExtendedEvent(additionalMinutes, oldMax, MaxTimeInMinutes));
    }

    public void UpdateNotificationSettings(
        bool? sendInvitationsAutomatically = null,
        bool? sendResultsAutomatically = null)
    {
        var oldSendInvite = SendInvitationsAutomatically;
        var oldSendResults = SendResultsAutomatically;

        // Can update sendInvitationsAutomatically only if pending and invitation not yet sent
        if (sendInvitationsAutomatically.HasValue &&
            !IsAnonymized &&
            Status == RefTestStatus.Pending &&
            !InvitationSentAt.HasValue)
        {
            if (oldSendInvite != sendInvitationsAutomatically.Value && Schedule is { } schedule)
            {
                var mode = sendInvitationsAutomatically.Value ? InvitationMode.AsSoonAsEligible : InvitationMode.Disabled;
                ReplaceSchedule(new RefTestSchedule(mode, null, schedule.OpensAtUtc, schedule.StartBeforeUtc,
                    schedule.TimeZoneId, schedule.ValiditySeconds));
            }
            else
                SendInvitationsAutomatically = sendInvitationsAutomatically.Value;
        }

        // A score receipt is not a full review receipt. A participant may still be owed a second stage.
        if (sendResultsAutomatically.HasValue &&
            !IsAnonymized &&
            Status != RefTestStatus.Expired &&
            (!ResultsSentAt.HasValue || PublicationKey.HasValue))
        {
            SendResultsAutomatically = sendResultsAutomatically.Value;
        }

        RaiseDomainEvent(new RefTestNotificationSettingsUpdatedEvent(
            oldSendInvite, SendInvitationsAutomatically,
            oldSendResults, SendResultsAutomatically));
    }

    public void RegenerateToken()
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot regenerate token for a RefTest whose consent has been withdrawn");

        if (!CanRegenerateToken())
            throw new InvalidRefTestStatusException(
                "Can only regenerate token for pending or expired tests");

        IssueToken();

        // Clear invitation sent flag so a new invitation will be sent with the new token
        if (InvitationSentAt.HasValue)
        {
            InvitationSentAt = null;
        }

        RaiseDomainEvent(new RefTestTokenRegeneratedEvent());
    }

    #endregion

    #region Reset Methods

    /// <summary>Validate before cancelling any jobs or clearing any answers.</summary>
    public void EnsureCanReset()
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot reset a RefTest whose consent has been withdrawn");

        if (HasPublicationData)
            throw new InvalidRefTestStatusException("A published result must be preserved. Create a new RefTest instead.");

        if (Status != RefTestStatus.InProgress && Status != RefTestStatus.Completed)
            throw new InvalidRefTestStatusException(
                "Cannot reset a pending or expired test - it's already in initial state when state is pending, when expired use revive instead");
    }

    public void SoftReset(bool regenerateToken = false)
    {
        EnsureCanReset();

        ClearCurrentNotice();

        // Clear progress data
        Status = RefTestStatus.Pending;
        StartedAt = null;
        CompletedAt = null;
        CurrentQuestionIndex = null;

        // Clear results
        QuestionScore = null;
        AnswerScore = null;
        AnswerTotal = null;
        Percentage = null;
        Passed = null;
        CompletionId = null;
        PublicationKey = null;
        SelectedAnswerIds = [];
        WrongQuestionIds = [];
        WrongAnswerIds = [];
        ResultsSentAt = null;
        Language = null;

        if (!regenerateToken)
        {
            RaiseDomainEvent(new RefTestSoftResetEvent(TokenRegenerated: false));
            return;
        }

        // Optionally regenerate token
        IssueToken();

        // Clear invitation sent flag so a new invitation will be sent with the new token
        InvitationSentAt = null;

        // Keep: CreatedAt (for audit trail)
        // Note: InvitationSentAt is cleared if the token is regenerated, preserved otherwise
        RaiseDomainEvent(new RefTestSoftResetEvent(TokenRegenerated: true));
    }

    public void HardReset(DateTime? now = null)
    {
        EnsureCanReset();

        ClearCurrentNotice();

        // Clear all progress and history
        Status = RefTestStatus.Pending;
        StartedAt = null;
        CompletedAt = null;
        CurrentQuestionIndex = null;
        InvitationSentAt = null;
        ResultsSentAt = null;

        // Clear results
        QuestionScore = null;
        AnswerScore = null;
        AnswerTotal = null;
        Percentage = null;
        Passed = null;
        CompletionId = null;
        PublicationKey = null;
        SelectedAnswerIds = [];
        WrongQuestionIds = [];
        WrongAnswerIds = [];
        Language = null;

        // Only a legacy unscheduled attempt derives its new deadline from this creation anchor.
        CreatedAt = Clock(now);

        // Always regenerate token for security
        IssueToken();
        RaiseDomainEvent(new RefTestHardResetEvent());
    }

    /// <summary>Validate before cancelling any jobs or issuing a replacement token.</summary>
    public void EnsureCanRevive()
    {
        if (IsAnonymized)
            throw new InvalidRefTestStatusException("Cannot revive a RefTest whose consent has been withdrawn");

        if (Status != RefTestStatus.Expired)
            throw new InvalidRefTestStatusException("Can only revive expired tests");
    }

    public void Revive(DateTime? now = null)
    {
        EnsureCanRevive();
        ClearCurrentNotice();

        Status = RefTestStatus.Pending;
        IssueToken();
        ExpiredAt = null;

        // Preserve the fresh timer for a legacy unscheduled attempt.
        CreatedAt = Clock(now);

        // Clear invitation sent flag so a new invitation will be sent with the new token
        InvitationSentAt = null;
        RaiseDomainEvent(new RefTestRevivedEvent());
    }

    /// <summary>
    /// Records, purely for the audit trail, that this RefTest was explicitly deleted by staff
    /// (a "RefTestDeleted" event, distinct from "RefTestAnonymized"). Raise this immediately
    /// before actually removing the record from the database — the audit trail itself is kept
    /// and expires on its own per the normal retention schedule, since it carries no reference
    /// back to the (now-gone) row.
    /// </summary>
    public void MarkDeleted()
    {
        RaiseDomainEvent(new RefTestDeletedEvent());
    }

    /// <summary>
    /// Irreversibly redacts personal data (name, email, token, rejection reason) in place while
    /// preserving the RefTest record and its audit trail for accountability — used by the public
    /// self-service "withdraw consent" flow, which (unlike a staff delete) never removes the
    /// record itself. Idempotent — calling it again also clears a legacy rejection reason from an
    /// already-anonymized record without changing its anonymization timestamp or token.
    /// </summary>
    public void Anonymize(DateTime? now = null)
    {
        RejectionReason = null;

        if (IsAnonymized)
        {
            EmailLookupKey = null;
            return;
        }

        FirstName = RedactedValue;
        LastName = RedactedValue;
        SetEmail(RedactedValue);
        EmailLookupKey = null;

        // Token must stay unique (unique index) — a random placeholder still hides the real
        // token value while satisfying that constraint, unlike a fixed "***" for every RefTest.
        Token = $"erased-{Guid.NewGuid():N}";
        ProtectedInvitationToken = null;
        IssuedToken = null;
        // PrivacyNoticeVersion and PrivacyNoticeAcceptedAt are deliberately retained. GDPR
        // Art. 7(1) requires the controller to be able to demonstrate that consent was given;
        // neither field identifies the participant once name, email and token are erased, so
        // keeping them costs nothing in privacy terms and preserves the evidence.
        IsAnonymized = true;
        AnonymizedAt = Clock(now);

        RaiseDomainEvent(new RefTestAnonymizedEvent());
    }

    /// <summary>
    /// Computes the normalized-email lookup key for an existing record during the application-side
    /// migration backfill. The caller must save this with the entity's concurrency token.
    /// </summary>
    public void BackfillEmailLookupKey()
    {
        if (EmailLookupKey is null && !IsAnonymized)
            EmailLookupKey = TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(Email));
    }

    private void SetEmail(string email)
    {
        Email = email;
        EmailLookupKey = TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(email));
    }

    #endregion

    #region Validation Helpers

    private bool CanUpdateBasicDetails() =>
        Status is RefTestStatus.Pending or RefTestStatus.PendingApproval or RefTestStatus.Rejected or RefTestStatus.Expired;

    private bool CanUpdateTestConfiguration() =>
        Status != RefTestStatus.InProgress && Status != RefTestStatus.Completed;

    private bool CanExtendTime() =>
        Status == RefTestStatus.InProgress;

    private bool CanRegenerateToken() =>
        Status == RefTestStatus.Pending;

    /// <summary>
    /// True once the participant's time limit has elapsed, including any admin extension
    /// (<see cref="ExtendTime"/> raises <see cref="MaxTimeInMinutes"/> in place) plus
    /// <see cref="DeadlineGrace"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="RefTestStatus.InProgress"/> on its own does not mean the test is still open:
    /// overdue tests are only closed when the expiration service next runs, so without this check
    /// a participant can keep answering during the gap between the deadline and that sweep.
    /// </remarks>
    public bool HasPassedDeadline(DateTime? now = null) =>
        StartedAt.HasValue &&
        RefTestExpirationRules.IsInProgressDue(StartedAt.Value, MaxTimeInMinutes, Clock(now));

    /// <summary>
    /// A participant may read the exam only while the timer is running. The submission
    /// grace covers answers in flight, without granting more time to read questions.
    /// </summary>
    public bool CanResumeAt(DateTime now) =>
        !IsAnonymized && Status == RefTestStatus.InProgress && StartedAt is { } start &&
        now < start.AddMinutes(MaxTimeInMinutes);

    // ponytail: falls back to the system clock when a caller passes no time; make `now` required
    // once every caller (including tests) supplies TimeProvider time.
    private static DateTime Clock(DateTime? now) => now ?? DateTime.UtcNow;

    /// <summary>
    /// Generates an invitation token. Tokens are the only credential guarding a participant's
    /// personal data and results, so they come from a cryptographic RNG — a GUID is unique but
    /// makes no secrecy guarantee.
    /// </summary>
    public static string HashToken(string token) => TokenService.Hash(token);

    public static bool IsValidTokenFormat(string? token) =>
        token is { Length: TokenLength } &&
        token.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public string GetIssuedToken() =>
        IssuedToken ?? throw new InvalidOperationException("No invitation token was issued for this RefTest.");

    private void IssueToken()
    {
        ProtectedInvitationToken = null;
        var token = TokenService.GenerateHex(TokenLength, lowercase: true);
        IssuedToken = token;
        Token = HashToken(token);
    }

    #endregion
}
