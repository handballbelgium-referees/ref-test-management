using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTestTemplates;

/// <summary>Detached values for review. A hidden explicit choice never becomes an inherited one.</summary>
public sealed record TemplatePreview(TemplateSummary Template, ExamCreationDefaults Defaults,
    ExamQuestionSelection? Selection, int NumberOfQuestions, int MaxTimeInMinutes,
    IReadOnlyList<string>? SpecificQuestionNumbers, InvitationMode? InvitationMode, bool? SendAutomatedResults,
    bool InheritScoring, ScoringRules? ScoringOverride, bool InheritPublication, PublicationRules? PublicationOverride,
    IReadOnlyList<TemplateProblem> Problems)
{
    internal static TemplatePreview From(TemplateSummary template, ReusableExamConfiguration config,
        ExamCreationDefaults defaults, List<TemplateProblem> problems, IReadOnlyList<int> missing)
    {
        bool Hidden(string field) => problems.Any(p => p.Field == field &&
            p.Code is "TEMPLATE_FORBIDDEN" or FeatureAccess.Disabled);

        var selection = Hidden("questions") ? (ExamQuestionSelection?)null : config.Questions.Mode;
        var numbers = selection == ExamQuestionSelection.Fixed ? config.Questions.Numbers : null;
        // A live revocation also covers the positions learned during a lookup.
        if (numbers is not null) problems.AddRange(missing.Select(TemplateProblem.Missing));
        return new(template, defaults, selection, config.Questions.Count, config.MaxTimeInMinutes, numbers,
            Hidden("invitations") ? null : config.InvitationMode, Hidden("results") ? null : config.SendAutomatedResults,
            config.ScoringOverride is null, Hidden("scoring") ? null : config.ScoringOverride,
            config.PublicationOverride is null, Hidden("publication") ? null : config.PublicationOverride,
            problems.AsReadOnly());
    }
}
