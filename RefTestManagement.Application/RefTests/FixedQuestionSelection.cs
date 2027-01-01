using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>A known refusal before the first creation write. Never include remote messages or numbers.</summary>
public sealed class FixedQuestionSelectionException : Exception
{
    internal const string Invalid = "REFTEST_QUESTIONS_INVALID";
    internal const string Missing = "REFTEST_QUESTIONS_MISSING";
    internal const string Unavailable = "REFTEST_QUESTIONS_UNAVAILABLE";

    internal FixedQuestionSelectionException(string code) : base(code) => Code = code;
    public string Code { get; }
}

/// <summary>One authoritative result, used only for the new sitting or standalone batch being confirmed.</summary>
public sealed record FixedQuestionSelection(IReadOnlyList<string> Numbers, IReadOnlyList<string> Ids)
{
    public static async Task<FixedQuestionSelection?> ResolveAsync(IIhfRulesQuestionsService service,
        int count, IReadOnlyList<string>? numbers, bool individual, CancellationToken ct)
    {
        if (numbers is null) return null;
        if (individual) throw new FixedQuestionSelectionException(FixedQuestionSelectionException.Invalid);

        QuestionSelectionSpec selection;
        try
        {
            selection = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, count, numbers);
        }
        catch (ArgumentException)
        {
            throw new FixedQuestionSelectionException(FixedQuestionSelectionException.Invalid);
        }

        return await CheckAsync(async () =>
        {
            var ids = await service.GetQuestionIdsByNumberAsync([.. selection.Numbers], ct);
            // The adapter orders actual matches and omits only numbers absent from a successful result.
            if (ids is null || ids.Count > count) throw new InvalidOperationException();
            RefTestBatchBuilder.ValidateDraw(ids, ids.Count);
            if (ids.Count < count) throw new FixedQuestionSelectionException(FixedQuestionSelectionException.Missing);
            return new FixedQuestionSelection(selection.Numbers, ids.ToArray());
        }, ct);
    }

    /// <summary>Return zero-based missing positions only. Never reuse these IDs for creation.</summary>
    public static async Task<IReadOnlyList<int>> MissingPositionsAsync(IIhfRulesQuestionsService service,
        QuestionSelectionSpec selection, CancellationToken ct)
    {
        if (selection.Mode != ExamQuestionSelection.Fixed) return [];
        return await CheckAsync(async () =>
        {
            var matches = await service.GetQuestionsByNumberAsync([.. selection.Numbers], ct);
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var match in matches)
            {
                if (match is null || !selection.Numbers.Contains(match.Number, StringComparer.Ordinal) ||
                    !ids.TryAdd(match.Number, match.Id))
                    throw new InvalidOperationException();
            }

            RefTestBatchBuilder.ValidateDraw([.. ids.Values], ids.Count);
            return Enumerable.Range(0, selection.Count).Where(i => !ids.ContainsKey(selection.Numbers[i])).ToArray();
        }, ct);
    }

    private static async Task<T> CheckAsync<T>(Func<Task<T>> lookup, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var result = await lookup();
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (FixedQuestionSelectionException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new FixedQuestionSelectionException(FixedQuestionSelectionException.Unavailable);
        }
    }
}
