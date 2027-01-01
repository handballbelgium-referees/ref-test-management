using System.Globalization;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.RefTestTemplates;

/// <summary>Only reusable options. Dates and recipients belong to the separate creation command.</summary>
public sealed record RefTestTemplateConfigurationInput(ExamQuestionSelection Selection, int NumberOfQuestions,
    int MaxTimeInMinutes, InvitationMode InvitationMode, bool SendAutomatedResults,
    IReadOnlyList<string>? SpecificQuestionNumbers = null, RefTestScoringInput? ScoringOverride = null,
    RefTestPublicationInput? PublicationOverride = null)
{
    internal ReusableExamConfiguration ToConfiguration()
    {
        try
        {
            return ExamDraftConfiguration.From(Selection, NumberOfQuestions, SpecificQuestionNumbers,
                MaxTimeInMinutes, InvitationMode, SendAutomatedResults, ScoringOverride?.ToRules(),
                PublicationOverride is null ? null : new(PublicationOverride.Score, PublicationOverride.Review));
        }
        catch (ArgumentException)
        {
            throw new TemplateException("TEMPLATE_INVALID");
        }
    }

    // Versions travel as decimal strings to preserve the entire Int64 value in browsers.
    internal static long ParseVersion(string version) =>
        version is { Length: > 0 and <= 19 } && version[0] != '0' &&
        long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value : throw new TemplateException("TEMPLATE_INVALID");
}

public sealed record CreateRefTestTemplateInput(bool InSession, string Name, string ExpectedCreationMarker,
    RefTestTemplateConfigurationInput Configuration);

public sealed record UpdateRefTestTemplateInput(Guid Id, string ExpectedVersion, bool InSession, string Name,
    string ExpectedCreationMarker, RefTestTemplateConfigurationInput Configuration);

public sealed record RetireRefTestTemplateInput(Guid Id, string ExpectedVersion, bool InSession);
