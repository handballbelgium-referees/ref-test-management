using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Map reusable choices from any authorized source without copying the source exam.</summary>
public static class ExamDraftConfiguration
{
    public static ReusableExamConfiguration From(ExamQuestionSelection mode, int count,
        IReadOnlyList<string>? numbers, int minutes, InvitationMode invitationMode, bool sendResults,
        ScoringRules? scoringOverride, PublicationRules? publicationOverride) =>
        new(new QuestionSelectionSpec(mode, count, numbers), minutes, invitationMode, sendResults,
            scoringOverride, publicationOverride);

    public static bool Compatible(ReusableExamConfiguration config, bool inSession) =>
        config.PublicationOverride?.IsValid(inSession) ?? true;
}
