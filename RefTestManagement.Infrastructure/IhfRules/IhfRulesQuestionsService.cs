using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;

public class IhfRulesQuestionsService(
    IIHFRulesQuestionsClient client,
    LanguageConfiguration languageConfiguration,
    ILogger<IhfRulesQuestionsService>? logger = null)
    : IIhfRulesQuestionsService
{
    public Task<List<string>> GetRandomQuestionIdsAsync(int count,
        CancellationToken cancellationToken = default) => LookupAsync<string>(cancellationToken, async () =>
    {
        var result = await client.GetRandomQuestionIds.ExecuteAsync(count, cancellationToken);
        if (result.Errors.Any() || result.Data is null)
            throw InvalidLookup();
        var nodes = result.Data.Questions.Nodes?.OfType<IGetRandomQuestionIds_Questions_Nodes>();
        return nodes is null ? [] : [.. nodes.Select(x => x.Id)];
    });

    public Task<List<string>> GetQuestionIdsByNumberAsync(List<string> numbers,
        CancellationToken cancellationToken = default) => LookupAsync<string>(cancellationToken, async () =>
    {
        var result = await client.GetQuestionsByNumber.ExecuteAsync([.. numbers], cancellationToken);
        if (result.Errors.Any() || result.Data?.QuestionsByNumber is not { } nodes)
            throw InvalidLookup();

        // The list can be reordered, omit missing rows or contain null placeholders. Only
        // actual matches are returned so creation can refuse a partial set before any write.
        var questionDict = new Dictionary<string, string>(StringComparer.Ordinal);
        var requested = numbers.ToHashSet(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node is null) continue;
            if (node is not IGetQuestionsByNumber_QuestionsByNumber_Question question ||
                string.IsNullOrWhiteSpace(question.Id) || !requested.Contains(question.Number) ||
                !questionDict.TryAdd(question.Number, question.Id))
                throw InvalidLookup();
        }

        // Return question IDs in the same order as the input numbers
        return
        [
            .. numbers.Where(questionDict.ContainsKey)
                .Select(number => questionDict[number])
        ];
    });

    public async Task<List<Question>> GetQuestionsByIdAsync(IReadOnlyList<string> ids, bool includeNumber = false,
        bool includeIsCorrect = false, bool randomAnswerOrder = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // NOTE: The IHF Rules Questions API requires an explicit OrderBy key for cursor pagination
            // (see api-ihf-rules-questions QuestionNode.GetAnswers). Passing a null order (as previously
            // done when randomAnswerOrder was true) causes an "Unexpected Execution Error" from the
            // remote service. We always request a deterministic order and shuffle client-side instead.
            var result = await client.GetQuestionsById.ExecuteAsync([.. ids], includeNumber, includeIsCorrect,
                [
                    new AnswerSortInput
                    {
                        Number = SortEnumType.Asc
                    }
                ], cancellationToken);
            if (result.Errors.Any() || result.Data is null)
                throw InvalidLookup();
            var nodes = result.Data.QuestionsById.OfType<GetQuestionsById_QuestionsById_Question>();

            // Convert nodes to dictionary for fast lookup
            var questionDict = nodes?.ToDictionary(x => x.Id, x =>
            {
                var questionPhrases = x.Translations?.Deserialize<Dictionary<string, string>>() ??
                                      new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(x.Phrase))
                    questionPhrases[languageConfiguration.DefaultPhraseLanguage] = x.Phrase;

                var answers = x.Answers.Nodes?.OfType<IGetQuestionsById_QuestionsById_Answers_Nodes>().Select(a =>
                {
                    var answerTranslations = a.Translations?.Deserialize<Dictionary<string, string>>() ??
                                             new Dictionary<string, string>();
                    if (!string.IsNullOrEmpty(a.Phrase))
                        answerTranslations[languageConfiguration.DefaultPhraseLanguage] = a.Phrase;
                    return new Answer(a.Id, answerTranslations)
                    {
                        Number = a.Number,
                        // The running exam omits this field. A review requires the official value.
                        IsCorrect = includeIsCorrect
                            ? a.IsCorrect ?? throw new InvalidDataException("Missing answer correctness.")
                            : false
                    };
                }).ToList() ?? [];

                // The remote service always returns answers ordered by number (see the deterministic
                // order requested above). Shuffle client-side when random order was requested instead
                // of relying on the remote API to randomize, since that path triggers a paging bug.
                if (randomAnswerOrder)
                    answers = [.. answers.OrderBy(_ => Random.Shared.Next())];

                return new Question(x.Id, questionPhrases, answers)
                {
                    Number = x.Number ?? string.Empty,
                };
            }) ?? new Dictionary<string, Question>();

            // Return questions in the same order as the input IDs
            return
            [
                .. ids.Where(questionDict.ContainsKey)
                    .Select(id => questionDict[id])
            ];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Preserve the application exception contract without retaining any upstream graph.
            throw new RulesQuestionsUnavailableException(
                "Failed to load questions from the IHF Rules service.", QuestionFailure());
        }
    }

    public Task<List<Question>> SearchQuestionsByNumberAsync(string? number,
        CancellationToken cancellationToken = default) => LookupAsync<Question>(cancellationToken, async () =>
    {
        var result = await client.SearchQuestionsByNumber.ExecuteAsync(number, cancellationToken);
        if (result.Errors.Any() || result.Data is null)
            throw InvalidLookup();
        var nodes = result.Data.Questions.Nodes?.OfType<SearchQuestionsByNumber_Questions_Nodes_Question>();
        return nodes?.Select(x =>
        {
            var questionPhrases = x.Translations?.Deserialize<Dictionary<string, string>>() ??
                                  new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(x.Phrase))
                questionPhrases[languageConfiguration.DefaultPhraseLanguage] = x.Phrase;

            return new Question(x.Id, questionPhrases, [])
            {
                Number = x.Number ?? string.Empty
            };
        }).ToList() ?? [];
    });

    public Task<List<Question>> GetQuestionsByNumberAsync(List<string> numbers,
        CancellationToken cancellationToken = default) => LookupAsync<Question>(cancellationToken, async () =>
    {
        var result = await client.GetQuestionsByNumbers.ExecuteAsync(numbers, cancellationToken);
        if (result.Errors.Any() || result.Data?.QuestionsByNumber is not { } nodes)
            throw InvalidLookup();
        var questions = new List<Question>();
        foreach (var node in nodes)
        {
            if (node is null) continue;
            if (node is not GetQuestionsByNumbers_QuestionsByNumber_Question x ||
                string.IsNullOrWhiteSpace(x.Id) || string.IsNullOrWhiteSpace(x.Number))
                throw InvalidLookup();
            var questionPhrases = x.Translations?.Deserialize<Dictionary<string, string>>() ??
                                  new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(x.Phrase))
                questionPhrases[languageConfiguration.DefaultPhraseLanguage] = x.Phrase;

            questions.Add(new Question(x.Id, questionPhrases, []) { Number = x.Number });
        }
        return questions;
    });

    private async Task<List<T>> LookupAsync<T>(CancellationToken cancellationToken, Func<Task<List<T>>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // GraphQL errors, transport exceptions and deserialization failures can contain
            // the request and response. Keep their contents inside the adapter.
            throw QuestionFailure();
        }
    }

    private InvalidOperationException QuestionFailure()
    {
        OperationalDiagnostic.Write(logger, DiagnosticCode.QuestionsUnavailable, DiagnosticOperation.Questions,
            DiagnosticOutcome.Unavailable, LogLevel.Warning);
        return InvalidLookup();
    }

    private static InvalidOperationException InvalidLookup() =>
        new("The question lookup response was incomplete or invalid.");

    public async Task<ScoreCalculation> CalculateScoreAsync(IReadOnlyList<string> questionIds,
        IReadOnlyList<string> selectedAnswerIds,
        ScoringPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        // All five inputs are nullable upstream. Omitting zero or false would restore service defaults.
        var scoreConfiguration = policy.Rules;
        var scoreConfigInput = new ScoreConfigurationInput
        {
            Correct = scoreConfiguration.Correct,
            InCorrect = scoreConfiguration.InCorrect,
            NotAnswered = scoreConfiguration.NotAnswered,
            NegativeScore = scoreConfiguration.NegativeScore,
            PenalizeGuessingStrategy = scoreConfiguration.PenalizeGuessingStrategy
        };

        try
        {
            var result = await client.CalculateScore.ExecuteAsync(
                questionIds, selectedAnswerIds, scoreConfigInput, cancellationToken);
            if (!result.Errors.Any() && result.Data?.CalculateScore is { } score)
            {
                // IHF's percentage is localized display text. A partially correct question can
                // earn points even though it appears in the official set of missed questions.
                var (percentage, _) = policy.Grade(score.Score, score.Total);
                return new ScoreCalculation(
                    questionIds.Count(id => !score.WrongQuestionsIds.Contains(id)),
                    score.Score, questionIds.Count, score.Total, percentage,
                    [.. score.WrongQuestionsIds], [.. score.WrongAnswerIds]);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Transport and deserialization exceptions can include the upstream response.
            // Neither the participant nor a retried expiration job should receive that data.
        }

        OperationalDiagnostic.Write(logger, DiagnosticCode.ScoringUnavailable, DiagnosticOperation.Scoring,
            DiagnosticOutcome.Unavailable, LogLevel.Warning);
        throw new ScoringUnavailableException();
    }
}
