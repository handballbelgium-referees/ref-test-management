using System.Linq.Expressions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public static class RefTestMappings
{
    public static readonly Expression<Func<RefTest, RefTestDto>> ToDto = Project(true, true);

    public static Expression<Func<RefTest, RefTestDto>> ForList(bool includeResults) => Project(includeResults, false);

    private static Expression<Func<RefTest, RefTestDto>> Project(bool includeResults, bool detail) =>
        refTest => new RefTestDto
        {
            Id = refTest.Id,
            Version = refTest.Version,
            PublicationInSession = detail ? refTest.ExamSessionEntryId.HasValue : null,
            Title = refTest.Title == null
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
                && refTest.Status != RefTestStatus.InProgress && refTest.Status != RefTestStatus.Completed,
            Token = null,
            SendInvitationsAutomatically = refTest.SendInvitationsAutomatically,
            InvitationSent = refTest.InvitationSentAt.HasValue,
            NumberOfQuestions = refTest.NumberOfQuestions,
            MaxTimeInMinutes = refTest.MaxTimeInMinutes,
            QuestionIds = refTest.QuestionIds,
            QuestionTotal = includeResults ? refTest.QuestionIds.Count : 0,
            CreatedAt = refTest.CreatedAt,
            StartedAt = refTest.StartedAt,
            CompletedAt = refTest.CompletedAt,
            Status = refTest.Status,
            CurrentQuestionIndex = refTest.CurrentQuestionIndex,
            QuestionScore = includeResults ? refTest.QuestionScore : null,
            AnswerScore = includeResults ? refTest.AnswerScore : null,
            AnswerTotal = includeResults ? refTest.AnswerTotal : null,
            Percentage = includeResults ? refTest.Percentage : null,
            SelectedAnswerIds = refTest.SelectedAnswerIds,
            WrongQuestionIds = refTest.WrongQuestionIds,
            WrongAnswerIds = refTest.WrongAnswerIds,
            SendResultsAutomatically = refTest.SendResultsAutomatically,
            ResultsSent = includeResults && refTest.ResultsSentAt.HasValue,
            Language = refTest.Language,
            Duration = Elapsed(refTest.StartedAt, refTest.CompletedAt),
            RejectionReason = refTest.RejectionReason,
            ScheduledAt = refTest.ScheduledAt,
            IsAnonymized = refTest.IsAnonymized,
            AnonymizedAt = refTest.AnonymizedAt
        };

    // MySQL can return a number for timestamp subtraction. Project the two timestamps
    // and calculate the nullable duration in .NET when materializing each result.
    private static TimeSpan? Elapsed(DateTime? startedAt, DateTime? completedAt) => completedAt - startedAt;
}
