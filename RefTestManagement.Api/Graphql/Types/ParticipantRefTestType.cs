using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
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
        descriptor.Field(x => x.NoticeOfferRevision);
        descriptor.Field(x => x.NoticeReceiptId);
        descriptor.Field(x => x.Name).Description("The participant name");
        descriptor.Field(x => x.Email).Description("The participant email");
        descriptor.Field(x => x.NumberOfQuestions).Description("Number of questions");
        descriptor.Field(x => x.MaxTimeInMinutes).Description("Maximum time in minutes");
        descriptor.Field(x => x.ServerTimeUtc).Description("Server time when this participant's availability was evaluated");
        descriptor.Field(x => x.OpensAtUtc).Description("First instant at which the participant may start");
        descriptor.Field(x => x.StartBeforeUtc).Description("Exclusive start deadline. A running exam keeps its own timer");
        descriptor.Field(x => x.TimeZoneId).Description("IANA time zone for displaying the exam window");
        descriptor.Field(x => x.Availability).Description("Exam availability at the reported server time");
        descriptor.Field(x => x.ScoreAvailability).Description("Whether the completed score has been released");
        descriptor.Field(x => x.ReviewAvailability).Description("Whether the completed answer review has been released");
        descriptor.Field(x => x.StartedAt).Description("Start date and time");
        descriptor.Field(x => x.Status).Description("The RefTest status");
        descriptor.Field(x => x.CurrentQuestionIndex).Description("Current question index");
        descriptor.Field(x => x.SelectedAnswerIds).Description("Selected answer ids");
        descriptor.Field(x => x.QuestionTotal).Description("Total possible question score");
        descriptor.Field(x => x.QuestionScore).Description("Score based on fully correct questions");
        descriptor.Field(x => x.AnswerScore).Description("Score based on individual answers");
        descriptor.Field(x => x.AnswerTotal).Description("Total possible answer score");
        descriptor.Field(x => x.Percentage).Description("Percentage of available points earned");
        descriptor.Field(x => x.PassingPercentage).Description("Recorded threshold, only for a completed result with known rules");
        descriptor.Field(x => x.ScoringOutcome).Description("Recorded outcome, only after completion");
        descriptor.Field(x => x.SendResultsAutomatically)
            .Description("Whether results are sent automatically");
        descriptor.Field(x => x.ResultsSent).Description("Whether results were sent");
        descriptor.Field("questions")
            .Description("Questions for this participant RefTest")
            .Resolve(
                (ctx, ct) =>
                {
                    var refTest = ctx.Parent<ParticipantRefTestDto>();
                    var running = refTest.Availability == ParticipantAvailability.Running &&
                        refTest.Status == RefTestStatus.InProgress;
                    var review = refTest.Availability == ParticipantAvailability.Completed &&
                        refTest.Status == RefTestStatus.Completed &&
                        refTest.ScoreAvailability == ParticipantResultAvailability.Released &&
                        refTest.ReviewAvailability == ParticipantResultAvailability.Released;
                    if ((!running && !review) || refTest.QuestionIds.Count == 0)
                        return Task.FromResult<List<ParticipantQuestionDto>>([]);

                    return GetQuestions(refTest, ctx.Service<IIhfRulesQuestionsService>(), review, ct);
                });
    }

    private static async Task<List<ParticipantQuestionDto>> GetQuestions(
        ParticipantRefTestDto refTest,
        IIhfRulesQuestionsService service,
        bool review,
        CancellationToken cancellationToken)
    {
        List<Question> questions;
        try
        {
            questions = await service.GetQuestionsByIdAsync(
                refTest.QuestionIds, includeNumber: review, includeIsCorrect: review,
                randomAnswerOrder: false, cancellationToken: cancellationToken);
        }
        catch (Exception) when (review && !cancellationToken.IsCancellationRequested)
        {
            // A retry can recover the review. Never discard an already available score or expose
            // an upstream error in the participant's response.
            return [];
        }

        if (review)
        {
            var ordered = CompleteReview(refTest, questions);
            if (ordered is null)
                return [];
            questions = ordered;
        }

        return questions.Select(question =>
        {
            var participantQuestion = question.ToParticipantDto();
            return new ParticipantQuestionDto
            {
                Id = participantQuestion.Id,
                Number = review ? participantQuestion.Number : null,
                Phrase = participantQuestion.Phrase,
                Answers = participantQuestion.Answers
                    .OrderBy(answer => GetStableAnswerOrderKey(refTest.Id, participantQuestion.Id, answer.Id))
                    .Select(answer => new ParticipantAnswerDto
                    {
                        Id = answer.Id,
                        Number = review ? answer.Number : null,
                        Phrase = answer.Phrase,
                        IsCorrect = review ? answer.IsCorrect : null
                    }).ToList()
            };
        }).ToList();
    }

    /// <summary>Bind the complete saved draw by ID. A partial key cannot identify wrong answers reliably.</summary>
    private static List<Question>? CompleteReview(ParticipantRefTestDto refTest, List<Question>? questions)
    {
        if (questions is null || questions.Count != refTest.QuestionIds.Count ||
            questions.Count != refTest.NumberOfQuestions)
            return null;

        var byId = new Dictionary<string, Question>(StringComparer.Ordinal);
        var answerIds = new HashSet<string>(StringComparer.Ordinal);
        static bool Missing(IDictionary<string, string>? phrases) =>
            phrases == null || phrases.Values.All(string.IsNullOrWhiteSpace);
        foreach (var question in questions)
        {
            if (question == null || string.IsNullOrWhiteSpace(question.Id) || !byId.TryAdd(question.Id, question) ||
                Missing(question.Phrase) || question.Answers is not { Count: > 0 } ||
                question.Answers.Any(a => a == null || string.IsNullOrWhiteSpace(a.Id) || Missing(a.Phrase) || !answerIds.Add(a.Id)) ||
                !question.Answers.Any(a => a.IsCorrect))
                return null;
        }

        // The official denominator also detects a missing unselected correct option.
        if (refTest.AnswerTotal is { } total && questions.Sum(q => q.Answers.Count(a => a.IsCorrect)) != total)
            return null;

        var ordered = new List<Question>(questions.Count);
        foreach (var id in refTest.QuestionIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !byId.Remove(id, out var question))
                return null;
            ordered.Add(question);
        }
        return refTest.SelectedAnswerIds.All(answerIds.Contains) ? ordered : null;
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
        descriptor.Field(x => x.Phrase).Type<AnyType>()
            .Resolve(ctx => JsonSerializer.SerializeToElement(ctx.Parent<ParticipantQuestionDto>().Phrase));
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
        descriptor.Field(x => x.Phrase).Type<AnyType>()
            .Resolve(ctx => JsonSerializer.SerializeToElement(ctx.Parent<ParticipantAnswerDto>().Phrase));
        descriptor.Field(x => x.IsCorrect);
    }
}
