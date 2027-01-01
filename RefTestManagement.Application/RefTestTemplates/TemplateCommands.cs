using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

namespace Handball.Belgium.RefTestManagement.Application.RefTestTemplates;

/// <summary>Expected refusals contain only stable codes and safe field locations.</summary>
public sealed class TemplateException(string code, IReadOnlyList<TemplateProblem>? problems = null) : Exception(code)
{
    public string Code { get; } = code;
    public IReadOnlyList<TemplateProblem> Problems { get; } = problems ?? [];
}

/// <summary>The marker belongs to this review only. Never copy it into the saved configuration.</summary>
internal sealed record TemplateSave(string Name, ReusableExamConfiguration Configuration, string ExpectedCreationMarker)
{
    internal void Validate(TemplateReview review, ReusableExamConfiguration? source)
    {
        review.Defaults.EnsureReviewed(ExpectedCreationMarker ?? string.Empty);
        if (source is not null) RequireValid(review.Problems(source, source: true));
        RequireValid(review.Problems(Configuration));
    }

    internal string NormalizeName()
    {
        try
        {
            return RefTestTemplate.NormalizeName(Name);
        }
        catch (ArgumentException)
        {
            throw new TemplateException("TEMPLATE_INVALID", [new("name", "TEMPLATE_INVALID")]);
        }
    }

    internal static void RequireValid(IReadOnlyList<TemplateProblem> problems)
    {
        if (problems.Count != 0) throw new TemplateException(problems[0].Code, problems);
    }
}

public sealed record TemplateProblem(string Field, string Code, int? Position = null)
{
    internal static TemplateProblem Missing(int position) =>
        new("questions", FixedQuestionSelectionException.Missing, position);
}
