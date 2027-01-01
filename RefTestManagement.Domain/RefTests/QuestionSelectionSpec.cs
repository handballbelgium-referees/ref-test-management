using System.Text;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

/// <summary>A draw instruction. Only a fixed selection has official numbers, never materialized IDs.</summary>
public sealed record QuestionSelectionSpec
{
    public const int Limit = 200;

    public QuestionSelectionSpec(ExamQuestionSelection mode, int count, IReadOnlyList<string>? numbers = null)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (count is < 1 or > Limit)
            throw new ArgumentOutOfRangeException(nameof(count));

        var expected = mode == ExamQuestionSelection.Fixed ? count : 0;
        if ((numbers?.Count ?? 0) != expected)
            throw new ArgumentException("The selected question count does not match the mode.", nameof(numbers));

        var snapshot = new string[expected];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < expected; index++)
        {
            var raw = numbers![index];
            if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl) || raw.Contains(','))
                throw new ArgumentException("Invalid question number.", nameof(numbers));
            var number = raw.Trim();
            if (number.Length > 256 || !IsWellFormed(number) || !seen.Add(number))
                throw new ArgumentException("Invalid or repeated question number.", nameof(numbers));
            snapshot[index] = number;
        }

        Mode = mode;
        Count = count;
        Numbers = Array.AsReadOnly(snapshot);
    }

    public ExamQuestionSelection Mode { get; }
    public int Count { get; }
    public IReadOnlyList<string> Numbers { get; }

    // JSON would otherwise substitute a replacement character, changing the official number.
    private static bool IsWellFormed(string number)
    {
        for (var index = 0; index < number.Length;)
        {
            if (!Rune.TryGetRuneAt(number, index, out var rune)) return false;
            index += rune.Utf16SequenceLength;
        }
        return true;
    }

    public bool Equals(QuestionSelectionSpec? other) =>
        other is not null && Mode == other.Mode && Count == other.Count &&
        Numbers.SequenceEqual(other.Numbers, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Mode);
        hash.Add(Count);
        foreach (var number in Numbers)
            hash.Add(number, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
