using Handball.Belgium.RefTestManagement.Domain.RefTests;

using Handball.Belgium.RefTestManagement.Application.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public static class RefTestExtensions
{
    public static RefTestDto ToDto(this RefTest refTest) => Map(refTest, null);

    public static RefTestDto ToDto(this RecipientCorrectionResult correction) =>
        Map(correction.Attempt, correction.Outcome);

    private static RefTestDto Map(RefTest refTest, RecipientCorrectionOutcome? correction)
    {
        return new RefTestDto
        {
            Id = refTest.Id,
            Version = refTest.Version,
            Title = refTest.Title is null
                ? null
                : new RefTestTitleDto
                {
                    Id = refTest.Title.Id,
                    Value = refTest.Title.Value
                },
            FirstName = refTest.FirstName,
            LastName = refTest.LastName,
            FullName = $"{refTest.FirstName} {refTest.LastName}",
            Email = refTest.Email,
            CanEditParticipantDetails = refTest.ExamSessionEntryId == null && !refTest.IsAnonymized
                && refTest.Status is not (RefTestStatus.InProgress or RefTestStatus.Completed),
            RecipientCorrectionOutcome = correction,
            Token = correction.HasValue ? null : refTest.IssuedToken,
            SendInvitationsAutomatically = refTest.SendInvitationsAutomatically,
            InvitationSent = refTest.InvitationSentAt.HasValue,
            NumberOfQuestions = refTest.NumberOfQuestions,
            MaxTimeInMinutes = refTest.MaxTimeInMinutes,
            QuestionIds = refTest.QuestionIds,
            QuestionTotal = refTest.QuestionIds.Count,
            CreatedAt = refTest.CreatedAt,
            StartedAt = refTest.StartedAt,
            CompletedAt = refTest.CompletedAt,
            Status = refTest.Status,
            CurrentQuestionIndex = refTest.CurrentQuestionIndex,
            QuestionScore = refTest.QuestionScore,
            AnswerScore = refTest.AnswerScore,
            AnswerTotal = refTest.AnswerTotal,
            Percentage = refTest.Percentage,
            SelectedAnswerIds = refTest.SelectedAnswerIds,
            WrongQuestionIds = refTest.WrongQuestionIds,
            WrongAnswerIds = refTest.WrongAnswerIds,
            SendResultsAutomatically = refTest.SendResultsAutomatically,
            ResultsSent = refTest.ResultsSentAt.HasValue,
            Language = refTest.Language,
            Duration = refTest is { CompletedAt: not null, StartedAt: not null }
                ? refTest.CompletedAt.Value - refTest.StartedAt.Value
                : null,
            RejectionReason = refTest.RejectionReason,
            ScheduledAt = refTest.ScheduledAt,
            IsAnonymized = refTest.IsAnonymized,
            AnonymizedAt = refTest.AnonymizedAt
        };
    }
}
