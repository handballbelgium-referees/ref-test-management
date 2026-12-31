using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public static class ParticipantRefTestMappings
{
    public static ParticipantRefTestDto ToParticipantDto(this RefTest refTest, DateTime now, TimeSpan expirationIfNotStarted)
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
        var showExam = availability is ParticipantAvailability.Running or ParticipantAvailability.Completed;
        var showResult = availability == ParticipantAvailability.Completed;
        return new ParticipantRefTestDto
        {
            Id = refTest.Id,
            Name = refTest.FullName,
            Email = refTest.Email,
            NumberOfQuestions = refTest.NumberOfQuestions,
            MaxTimeInMinutes = refTest.MaxTimeInMinutes,
            ServerTimeUtc = now,
            OpensAtUtc = window.OpensAtUtc,
            StartBeforeUtc = window.StartBeforeUtc,
            TimeZoneId = window.TimeZoneId,
            Availability = availability,
            QuestionIds = showExam ? refTest.QuestionIds : [],
            StartedAt = refTest.StartedAt,
            Status = refTest.Status,
            CurrentQuestionIndex = showExam ? refTest.CurrentQuestionIndex : null,
            SelectedAnswerIds = showExam ? refTest.SelectedAnswerIds : [],
            QuestionTotal = showExam ? refTest.QuestionTotal : 0,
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
