using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Validate the bank response before filtering, rendering or scoring an assignment.</summary>
public static class QuestionSetValidator
{
    public static List<Question> ValidateAndOrder(IReadOnlyList<string> ids, IReadOnlyList<Question> questions)
    {
        if (ids.Count == 0 || questions.Count != ids.Count)
            throw InvalidSet();

        var byId = new Dictionary<string, Question>(StringComparer.Ordinal);
        var answers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in questions)
        {
            if (string.IsNullOrWhiteSpace(question.Id) || !byId.TryAdd(question.Id, question)
                || !question.Phrase.Values.Any(text => !string.IsNullOrWhiteSpace(text))
                || question.Answers.Count == 0 || question.Answers.Any(answer =>
                    string.IsNullOrWhiteSpace(answer.Id) || !answers.Add(answer.Id)
                    || !answer.Phrase.Values.Any(text => !string.IsNullOrWhiteSpace(text))))
                throw InvalidSet();
        }

        var ordered = new List<Question>(ids.Count);
        foreach (var id in ids)
        {
            if (!byId.Remove(id, out var item)) throw InvalidSet();
            ordered.Add(item);
        }
        return ordered;
    }

    public static async Task<List<Question>> LoadAsync(IIhfRulesQuestionsService bank, IReadOnlyList<string> ids,
        bool includeNumber, bool includeIsCorrect, CancellationToken ct)
    {
        var questions = await bank.GetQuestionsByIdAsync(ids, includeNumber, includeIsCorrect,
            randomAnswerOrder: false, cancellationToken: ct);
        return ValidateAndOrder(ids, questions);
    }

    public static void ValidateSelections(IReadOnlyList<Question> questions, IReadOnlyList<string> selections)
    {
        var answers = questions.SelectMany(q => q.Answers).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        if (selections.Any(id => !answers.Remove(id)))
            throw new RefTestValidationException("The selected answers do not match this assessment.");
    }

    public static void ValidateScore(IReadOnlyList<Question> questions, ScoreCalculation score)
    {
        // The provider's Total counts correct answers, not questions. Require a contribution
        // from every question and compare that independent total with the verified answer key.
        var ids = questions.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        if (questions.Any(q => q.Answers.All(a => !a.IsCorrect)) ||
            score.AnswerTotal != questions.Sum(q => q.Answers.Count(a => a.IsCorrect)) ||
            score.QuestionTotal != questions.Count || score.WrongQuestionIds.Any(id => !ids.Remove(id)) ||
            score.QuestionScore != ids.Count)
            throw InvalidSet();
        ValidateSelections(questions, score.WrongAnswerIds);
    }

    private static RefTestValidationException InvalidSet() =>
        new("The question bank did not return a complete, consistent assessment.");
}
