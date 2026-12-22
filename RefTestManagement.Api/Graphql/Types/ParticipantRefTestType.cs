using Handball.Belgium.RefTestManagement.Application.RefTests;
using System.Security.Cryptography;
using System.Text;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Types;

public sealed class ParticipantRefTestType : ObjectType<ParticipantRefTestDto>
{
    protected override void Configure(IObjectTypeDescriptor<ParticipantRefTestDto> descriptor)
    {
        descriptor.Name("ParticipantRefTest");
        descriptor.Description("A RefTest view for its participant.");
        descriptor.BindFieldsExplicitly();

        descriptor.Field(x => x.Id).ID<RefTestDto>().Description("The RefTest id");
        descriptor.Field(x => x.Name).Description("The participant name");
        descriptor.Field(x => x.Email).Description("The participant email");
        descriptor.Field(x => x.NumberOfQuestions).Description("Number of questions");
        descriptor.Field(x => x.MaxTimeInMinutes).Description("Maximum time in minutes");
        descriptor.Field(x => x.SubmissionPending);
        descriptor.Field(x => x.SubmissionFailed);
        descriptor.Field(x => x.ProgressRevision);
        descriptor.Field(x => x.ProgressLanguage);
        descriptor.Field(x => x.ServerUtc);
        descriptor.Field(x => x.DeadlineUtc).Description("Visible UTC deadline, excluding submission grace");
        descriptor.Field(x => x.StartedAt).Description("Start date and time");
        descriptor.Field(x => x.Status).Description("The RefTest status");
        descriptor.Field(x => x.CurrentQuestionIndex).Description("Current question index");
        descriptor.Field(x => x.SelectedAnswerIds).Description("Selected answer ids");
        descriptor.Field(x => x.QuestionTotal).Description("Total possible question score");
        descriptor.Field(x => x.QuestionScore).Description("Score based on fully correct questions");
        descriptor.Field(x => x.AnswerScore).Description("Score based on individual answers");
        descriptor.Field(x => x.AnswerTotal).Description("Total possible answer score");
        descriptor.Field(x => x.Percentage).Description("Percentage of correct answers");
        descriptor.Field(x => x.SendResultsAutomatically)
            .Description("Whether results are sent automatically");
        descriptor.Field(x => x.ResultsSent).Description("Whether results were sent");
        descriptor.Field("questions")
            .Description("Questions for this participant RefTest")
            .Resolve(
                (ctx, ct) =>
                {
                    var refTest = ctx.Parent<ParticipantRefTestDto>();
                    return GetQuestions(refTest, ctx.Service<IIhfRulesQuestionsService>(), ct);
                });
    }

    internal static async Task<List<ParticipantQuestionDto>> GetQuestions(
        ParticipantRefTestDto refTest, IIhfRulesQuestionsService service, CancellationToken cancellationToken)
    {
        if (refTest.SubmissionPending || refTest.SubmissionFailed) return [];
        var completed = refTest.Status == RefTestStatus.Completed;
        RefTest.ValidateQuestions(refTest.NumberOfQuestions, refTest.QuestionIds);
        var questions = refTest.LoadedQuestions ?? await QuestionSetValidator.LoadAsync(
            service, refTest.QuestionIds, completed, completed, cancellationToken);

        return questions.Select(question =>
        {
            var participantQuestion = question.ToParticipantDto();
            return new ParticipantQuestionDto
            {
                Id = participantQuestion.Id,
                Number = completed ? participantQuestion.Number : null,
                Phrase = participantQuestion.Phrase,
                Answers = participantQuestion.Answers
                    .OrderBy(answer => GetStableAnswerOrderKey(refTest.Id, participantQuestion.Id, answer.Id))
                    .Select(answer => new ParticipantAnswerDto
                    {
                        Id = answer.Id,
                        Number = completed ? answer.Number : null,
                        Phrase = answer.Phrase,
                        IsCorrect = completed ? answer.IsCorrect : null
                    }).ToList()
            };
        }).ToList();
    }

    private static string GetStableAnswerOrderKey(Guid refTestId, string questionId, string answerId)
    {
        var input = Encoding.UTF8.GetBytes($"{refTestId:N}:{questionId}:{answerId}");
        return Convert.ToHexString(SHA256.HashData(input));
    }
}

public sealed class ParticipantQuestionType : ObjectType<ParticipantQuestionDto>
{
    protected override void Configure(IObjectTypeDescriptor<ParticipantQuestionDto> descriptor)
    {
        descriptor.Name("ParticipantQuestion");
        descriptor.BindFieldsExplicitly();
        descriptor.Field(x => x.Id);
        descriptor.Field(x => x.Number);
        descriptor.Field(x => x.Phrase).Type<AnyType>();
        descriptor.Field(x => x.Answers);
    }
}

public sealed class ParticipantAnswerType : ObjectType<ParticipantAnswerDto>
{
    protected override void Configure(IObjectTypeDescriptor<ParticipantAnswerDto> descriptor)
    {
        descriptor.Name("ParticipantAnswer");
        descriptor.BindFieldsExplicitly();
        descriptor.Field(x => x.Id);
        descriptor.Field(x => x.Number);
        descriptor.Field(x => x.Phrase).Type<AnyType>();
        descriptor.Field(x => x.IsCorrect);
    }
}
