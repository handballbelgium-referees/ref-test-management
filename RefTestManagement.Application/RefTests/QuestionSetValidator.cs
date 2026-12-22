using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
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

    // Cross-check the bank's result against the same answer key and rules used for this attempt.
    // Total counts correct options, including missed ones. Only selected distractors are wrong answers.
    public static void ValidateScore(IReadOnlyList<Question> questions, IReadOnlyList<string> selections,
        ScoreCalculation score, ScoreConfiguration rules)
    {
        var selected = selections.ToHashSet(StringComparer.Ordinal);
        var wrongQuestions = new HashSet<string>(StringComparer.Ordinal);
        var wrongAnswers = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        long points = 0;
        foreach (var question in questions)
        {
            var correct = question.Answers.Count(a => a.IsCorrect);
            if (correct == 0) throw InvalidSet();
            total += correct;

            var missed = 0;
            var incorrect = 0;
            foreach (var answer in question.Answers)
            {
                if (answer.IsCorrect)
                {
                    if (!selected.Contains(answer.Id)) missed++;
                }
                else if (selected.Contains(answer.Id))
                {
                    incorrect++;
                    wrongAnswers.Add(answer.Id);
                }
            }

            var guessed = rules.PenalizeGuessingStrategy && correct - missed + incorrect == question.Answers.Count;
            if (guessed || missed > 0 || incorrect > 0) wrongQuestions.Add(question.Id);
            if (guessed) continue;

            // The zero floor applies per question, before summing partial credit.
            var earned = (long)(correct - missed) * rules.Correct
                + (long)missed * rules.NotAnswered + (long)incorrect * rules.InCorrect;
            points += rules.NegativeScore ? earned : Math.Max(0, earned);
        }

        if (total == 0 || score.AnswerTotal != total || score.AnswerScore != points ||
            score.QuestionTotal != questions.Count || score.QuestionScore != questions.Count - wrongQuestions.Count ||
            score.WrongQuestionIds.Count != wrongQuestions.Count || !wrongQuestions.SetEquals(score.WrongQuestionIds) ||
            score.WrongAnswerIds.Count != wrongAnswers.Count || !wrongAnswers.SetEquals(score.WrongAnswerIds))
            throw InvalidSet();

        if (!ScorePercentage.Matches(score.Percentage, score.AnswerScore, total))
            throw InvalidSet();
    }

    private static RefTestValidationException InvalidSet() =>
        new("The question bank did not return a complete, consistent assessment.");
}
