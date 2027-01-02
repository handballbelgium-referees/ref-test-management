using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public static class ParticipantRefTestMappings
{
    public static ParticipantRefTestDto ToParticipantDto(this RefTest refTest, DateTime now, TimeSpan expirationIfNotStarted)
        => Project(refTest, now, expirationIfNotStarted, null, false);

    internal static async Task<ParticipantRefTestDto> ToParticipantDtoAsync(this RefTest refTest, DateTime now,
        TimeSpan validity, RefTestManagementContext context, CancellationToken ct)
    {
        if (refTest.Status != RefTestStatus.Completed || refTest.ExamSessionEntryId is not { } entryId)
            return refTest.ToParticipantDto(now, validity);

        // A participant credential proves access to one attempt. Never infer an active sitting
        // or a close from a deadline, another participant's result or a delivery flag.
        var binding = await (from entry in context.ExamSessionEntries
                             join session in context.ExamSessions on entry.SessionId equals session.Id
                             where entry.Id == entryId && entry.Disposition == ExamEntryDisposition.Active &&
                                   entry.Failure == null
                             select new { session.PublicationCycle, session.PublicationClosedAtUtc })
            .SingleOrDefaultAsync(ct);
        return Project(refTest, now, validity, binding?.PublicationCycle, binding?.PublicationClosedAtUtc <= now);
    }

    private static ParticipantRefTestDto Project(RefTest refTest, DateTime now, TimeSpan expirationIfNotStarted,
        long? cycle, bool closed)
    {
        var window = RefTestWindow.From(refTest, expirationIfNotStarted);
        var availability = refTest.Status switch
        {
            _ when refTest.IsAnonymized => ParticipantAvailability.Closed,
            RefTestStatus.Completed => ParticipantAvailability.Completed,
            RefTestStatus.InProgress when refTest.CanResumeAt(now) => ParticipantAvailability.Running,
            RefTestStatus.Pending when refTest.CanStartAt(now, expirationIfNotStarted) => ParticipantAvailability.Ready,
            RefTestStatus.Pending when now < window.OpensAtUtc => ParticipantAvailability.Waiting,
            _ => ParticipantAvailability.Closed
        };
        // All participant queries and mutations use this projection, including privacy acceptance.
        var state = refTest.PublicationState;
        var eligible = availability == ParticipantAvailability.Completed && refTest.PrivacyNoticeAcceptedAt.HasValue &&
            state != null && refTest.ExamSessionEntryId.HasValue == cycle.HasValue;
        var content = PublicationDecision.ReadAvailability(refTest.PublicationPolicy, state,
            refTest.PublicationKey.GetValueOrDefault(), eligible, cycle, closed, now);
        var showResult = content is PublicationContent.Score or PublicationContent.FullReview;
        var showReview = content == PublicationContent.FullReview;
        var showExam = availability == ParticipantAvailability.Running || showReview;
        ParticipantResultAvailability Visibility(bool released) => released ? ParticipantResultAvailability.Released :
            content.HasValue ? ParticipantResultAvailability.Pending : ParticipantResultAvailability.Unavailable;
        return new ParticipantRefTestDto
        {
            Id = refTest.Id,
            NoticeOfferRevision = refTest.Status is RefTestStatus.Pending or RefTestStatus.InProgress or RefTestStatus.Completed
                ? refTest.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            Name = refTest.FullName,
            Email = refTest.Email,
            NumberOfQuestions = refTest.NumberOfQuestions,
            MaxTimeInMinutes = refTest.MaxTimeInMinutes,
            ServerTimeUtc = now,
            OpensAtUtc = window.OpensAtUtc,
            StartBeforeUtc = window.StartBeforeUtc,
            TimeZoneId = window.TimeZoneId,
            Availability = availability,
            ScoreAvailability = Visibility(showResult),
            ReviewAvailability = Visibility(showReview),
            QuestionIds = showExam ? refTest.QuestionIds : [],
            StartedAt = refTest.StartedAt,
            Status = refTest.Status,
            CurrentQuestionIndex = showExam ? refTest.CurrentQuestionIndex : null,
            SelectedAnswerIds = showExam ? refTest.SelectedAnswerIds : [],
            QuestionTotal = showResult || showExam ? refTest.QuestionTotal : 0,
            QuestionScore = showResult ? refTest.QuestionScore : null,
            AnswerScore = showResult ? refTest.AnswerScore : null,
            AnswerTotal = showResult ? refTest.AnswerTotal : null,
            Percentage = showResult ? refTest.Percentage : null,
            PassingPercentage = showResult ? refTest.ScoringPolicy?.Rules.PassingPercentage : null,
            ScoringOutcome = showResult ? ScoringResults.Verify(true, refTest.Percentage, refTest.ScoringPolicy,
                refTest.Passed, refTest.CompletionId, refTest.AnswerScore, refTest.AnswerTotal) : null,
            SendResultsAutomatically = refTest.SendResultsAutomatically,
            ResultsSent = refTest.ResultsSentAt.HasValue
        };
    }

    public static ParticipantQuestionDto ToParticipantDto(this Question question) =>
        new()
        {
            Id = question.Id,
            Number = question.Number,
            Phrase = question.Phrase,
            Answers = question.Answers.Select(answer => new ParticipantAnswerDto
            {
                Id = answer.Id,
                Number = answer.Number,
                Phrase = answer.Phrase,
                IsCorrect = answer.IsCorrect
            }).ToList()
        };
}
