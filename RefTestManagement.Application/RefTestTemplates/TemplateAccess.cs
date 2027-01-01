using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.RefTestTemplates;

/// <summary>Live staff permissions resolved by the authenticated host for one decision.</summary>
public sealed record TemplateAccess(bool View, bool Edit, bool Create, bool CreateSession, bool NeedsApproval,
    bool CanLookup, bool CanScore, bool CanPublish)
{
    internal void Require(bool inSession, bool write)
    {
        if (!View || !Create || inSession && !CreateSession || write && !Edit)
            throw new TemplateException("TEMPLATE_FORBIDDEN");
    }
}

/// <summary>Only the destination and the reusable options apply before a real roster and dates exist.</summary>
internal sealed record TemplateReview(TemplateAccess Access, FeatureSelection Features,
    ExamCreationDefaults Defaults, bool InSession)
{
    internal static TemplateReview From(TemplateAccess access, SettingsValues values, bool inSession)
    {
        FeatureAccess.Require(values.Features, FeatureTemplates, inSession ? FeatureCreateSessions : FeatureCreateStandalone);
        if (access.NeedsApproval) FeatureAccess.Require(values.Features, FeatureSubmitForApproval);
        return new(access, values.Features, ExamCreationDefaults.From(values, inSession), inSession);
    }

    internal List<TemplateProblem> Problems(ReusableExamConfiguration config, bool source = false)
    {
        var problems = new List<TemplateProblem>();
        void Check(string field, bool granted, bool enabled)
        {
            if (!granted) problems.Add(new(field, "TEMPLATE_FORBIDDEN"));
            else if (!enabled) problems.Add(new(field, FeatureAccess.Disabled));
        }

        if (config.Questions.Mode == ExamQuestionSelection.Fixed)
            Check("questions", Access.CanLookup, Features.Available(FeatureChooseQuestions) &&
                Features.Available(FeatureLookupQuestions));
        if (config.Questions.Mode == ExamQuestionSelection.RandomPerParticipant)
            Check("questions", true, Features.Available(FeatureIndividualDraw));
        if (config.InvitationMode != InvitationMode.Disabled)
            Check("invitations", true, Features.Available(FeatureNewAutoInvitations) &&
                (config.InvitationMode == InvitationMode.AsSoonAsEligible || Features.Available(FeatureCustomWindows)));
        if (config.SendAutomatedResults)
            Check("results", true, Features.Available(FeatureNewAutoResults));
        if (config.ScoringOverride is not null)
            Check("scoring", Access.CanScore, Features.Available(FeatureCustomScoring));
        if (config.PublicationOverride is not null)
        {
            // A visible, incompatible source policy may be corrected. A hidden one cannot be replaced.
            if (!Access.CanPublish || !Features.Available(FeatureCustomPublication))
                Check("publication", Access.CanPublish, false);
            else if (!source && !ExamDraftConfiguration.Compatible(config, InSession))
                problems.Add(new("publication", "REFTEST_PUBLICATION_INVALID"));
        }
        return problems;
    }
}
