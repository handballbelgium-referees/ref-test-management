using System.Globalization;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>List responses have no path to the template document or a staff identity.</summary>
public sealed record RefTestTemplateItem(Guid Id, string Name, string Version)
{
    internal static RefTestTemplateItem From(TemplateSummary source) =>
        new(source.Id, source.Name, source.Version.ToString(CultureInfo.InvariantCulture));
}

public sealed record RefTestTemplatePage(IReadOnlyList<RefTestTemplateItem> Items, bool HasMore);

public sealed record RefTestTemplateProblem(string Field, string Code, int? Position)
{
    internal static RefTestTemplateProblem From(TemplateProblem problem) =>
        new(problem.Field, problem.Code, problem.Position);
}

public sealed record RefTestTemplateScoring(int PassingPercentage, int InCorrect, int NotAnswered,
    bool NegativeScore, bool PenalizeGuessingStrategy);

public sealed record RefTestTemplatePublication(PublicationMode Score, PublicationMode Review);

/// <summary>Only expose the detached values approved by the destination and current field permissions.</summary>
public sealed record RefTestTemplatePreview(Guid Id, string Name, string Version, ExamCreationDefaultsDto Defaults,
    ExamQuestionSelection? Selection, int NumberOfQuestions, int MaxTimeInMinutes,
    IReadOnlyList<string>? SpecificQuestionNumbers, InvitationMode? InvitationMode, bool? SendAutomatedResults,
    bool InheritScoring, RefTestTemplateScoring? ScoringOverride,
    bool InheritPublication, RefTestTemplatePublication? PublicationOverride,
    IReadOnlyList<RefTestTemplateProblem> Problems)
{
    internal static RefTestTemplatePreview From(TemplatePreview preview, bool inSession)
    {
        var item = RefTestTemplateItem.From(preview.Template);
        var defaults = preview.Defaults;
        // The ordinary editor needs the allowed choices from this same reviewed snapshot.
        var choices = Enum.GetValues<PublicationMode>();
        var valid = (from score in choices from review in choices
            let pair = new PublicationRules(score, review) where pair.IsValid(inSession) select pair).ToArray();
        return new(item.Id, item.Name, item.Version,
            new(defaults.ValiditySeconds, defaults.Marker, defaults.Scoring,
                new(RefTestPublicationDefaults.Revision, defaults.Publication.Score, defaults.Publication.Review,
                    [.. valid.Select(p => p.Score).Distinct()], [.. valid.Select(p => p.Review).Distinct()])),
            preview.Selection, preview.NumberOfQuestions, preview.MaxTimeInMinutes,
            preview.SpecificQuestionNumbers, preview.InvitationMode, preview.SendAutomatedResults,
            preview.InheritScoring, preview.ScoringOverride is { } scoring
                ? new(scoring.PassingPercentage, scoring.InCorrect, scoring.NotAnswered,
                    scoring.NegativeScore, scoring.PenalizeGuessingStrategy) : null,
            preview.InheritPublication, preview.PublicationOverride is { } publication
                ? new(publication.Score, publication.Review) : null,
            [.. preview.Problems.Select(RefTestTemplateProblem.From)]);
    }
}
