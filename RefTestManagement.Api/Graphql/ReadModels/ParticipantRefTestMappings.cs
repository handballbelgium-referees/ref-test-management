using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public static class ParticipantRefTestMappings
{
    // Opaque optimistic version. Possession is never a substitute for session validation.
    public static string ProgressRevision(this RefTest test) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{test.Id:N}/{test.Version}"))));

    public static ParticipantRefTestDto ToParticipantDto(this RefTest refTest, DateTime? serverUtc = null,
        IReadOnlyList<Question>? loadedQuestions = null, bool submissionFailed = false) =>
        new()
        {
            Id = refTest.Id,
            Name = refTest.FullName,
            Email = refTest.Email,
            NumberOfQuestions = refTest.NumberOfQuestions,
            MaxTimeInMinutes = refTest.MaxTimeInMinutes,
            QuestionIds = refTest.QuestionIds,
            LoadedQuestions = loadedQuestions,
            SubmissionPending = refTest.PendingSubmissionId.HasValue && !submissionFailed,
            SubmissionFailed = submissionFailed,
            ProgressRevision = refTest.ProgressRevision(),
            ProgressLanguage = refTest.Language,
            ServerUtc = serverUtc ?? DateTime.UtcNow,
            DeadlineUtc = refTest.StartedAt is { } start && refTest.Status == RefTestStatus.InProgress
                && RefTestDuration.CanProject(start, refTest.MaxTimeInMinutes)
                ? DateTime.SpecifyKind(start, DateTimeKind.Utc).AddMinutes(refTest.MaxTimeInMinutes)
                : null,
            StartedAt = refTest.StartedAt,
            Status = refTest.Status,
            CurrentQuestionIndex = refTest.CurrentQuestionIndex,
            SelectedAnswerIds = refTest.SelectedAnswerIds,
            QuestionTotal = refTest.QuestionTotal,
            QuestionScore = refTest.QuestionScore,
            AnswerScore = refTest.AnswerScore,
            AnswerTotal = refTest.AnswerTotal,
            Percentage = refTest.Percentage,
            SendResultsAutomatically = refTest.SendResultsAutomatically,
            ResultsSent = refTest.ResultsSentAt.HasValue
        };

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
