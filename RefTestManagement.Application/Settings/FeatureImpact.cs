using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

public enum ExistingExamEffect { KeepCommitments, KeepPolicies, KeepAccess, KeepReleases, KeepApprovals }
public enum QueueEffect { Unchanged, KeepQueued, HoldAndRevalidate, RequireNewReport, RecheckFormats }

/// <summary>Stable consequences used by both the administrative view and the protected confirmation.</summary>
public sealed record FeatureImpact(bool Configured, bool Available, ImmutableArray<SettingId> BlockedBy,
    ExistingExamEffect Existing, QueueEffect Queue, SettingId? QueueId)
{
    public static FeatureImpact Describe(FeatureDefinition definition, FeatureSelection selection)
    {
        var id = definition.Id;
        var blocked = definition.Requires.Where(key => !selection.Available(key));
        if (!definition.AnyOf.IsEmpty && !definition.AnyOf.Any(selection.Available))
            blocked = blocked.Concat(definition.AnyOf);
        var existing = id switch
        {
            FeatureTemplates or FeatureCustomScoring or FeatureCustomWindows or FeatureMoveAttemptWindow or FeatureMoveSessionWindow
                or FeatureGrantExtraTime or FeatureChooseQuestions or FeatureIndividualDraw => ExistingExamEffect.KeepPolicies,
            FeatureCustomPublication or FeatureNewAutoResults or FeatureRequestResults or FeatureDispatchResults
                or FeatureStaffQuestionReview => ExistingExamEffect.KeepReleases,
            FeatureSubmitForApproval or FeatureNotifyApprovers or FeatureDispatchApproverNotices or FeatureNotifyDecisions
                or FeatureDispatchDecisionNotices => ExistingExamEffect.KeepApprovals,
            FeatureCreateStandalone or FeatureCreateSessions or FeatureAddSessionEntries or FeatureRotateLink
                or FeatureDispatchInvitations or FeatureNewAutoInvitations or FeatureRequestInvitations => ExistingExamEffect.KeepAccess,
            _ => ExistingExamEffect.KeepCommitments
        };
        var queue = definition.Impact switch
        {
            FeatureImpactKind.Admission => QueueEffect.KeepQueued,
            FeatureImpactKind.Dispatch when id == FeatureDispatchReports => QueueEffect.RequireNewReport,
            FeatureImpactKind.Dispatch => QueueEffect.HoldAndRevalidate,
            FeatureImpactKind.Attachment => QueueEffect.RecheckFormats,
            _ => QueueEffect.Unchanged
        };
        SettingId? queueId = id switch
        {
            FeatureNewAutoInvitations or FeatureRequestInvitations or FeatureDispatchInvitations => FeatureDispatchInvitations,
            FeatureNewAutoResults or FeatureRequestResults or FeatureDispatchResults => FeatureDispatchResults,
            FeatureNotifyApprovers or FeatureDispatchApproverNotices => FeatureDispatchApproverNotices,
            FeatureNotifyDecisions or FeatureDispatchDecisionNotices => FeatureDispatchDecisionNotices,
            FeatureRequestReports or FeatureDispatchReports or FeatureReportPdf or FeatureReportExcel => FeatureDispatchReports,
            _ => null
        };
        return new(selection[id], selection.Available(id), [.. blocked], existing, queue, queueId);
    }

    public static ImmutableArray<FeatureChange> Changes(FeatureSelection before, FeatureSelection after,
        IReadOnlyList<SettingsChange> actions)
    {
        var changed = new HashSet<SettingId>(actions.Select(action => action.Id));
        if (!changed.Any(FeatureCatalog.IsFeature))
            return [];

        var changes = ImmutableArray.CreateBuilder<FeatureChange>();
        foreach (var feature in FeatureCatalog.All)
        {
            var old = Describe(feature, before);
            var next = Describe(feature, after);
            var direct = changed.Contains(feature.Id);
            if (direct || old.Available != next.Available || !old.BlockedBy.SequenceEqual(next.BlockedBy))
                changes.Add(new(feature.Id, direct, old, next));
        }
        return changes.ToImmutable();
    }
}

public sealed record FeatureChange(SettingId Id, bool Direct, FeatureImpact Before, FeatureImpact After);

/// <summary>Counts describe jobs, including result planning work. They are never a promise of messages sent.</summary>
public sealed record FeatureQueueCount(SettingId Id, int Pending, int Held, int Processing);

public sealed record FeatureQueues(DateTime ObservedAtUtc, IReadOnlyList<FeatureQueueCount> Categories)
{
    public static async Task<FeatureQueues?> ObserveAsync(ISettingsStore store, TimeProvider clock, CancellationToken ct)
    {
        if (store is not ISettingsQueueReader reader)
            return null;
        try
        {
            var counts = await reader.ReadQueueCountsAsync(ct);
            return new(clock.GetUtcNow().UtcDateTime, counts);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Counts are advisory. A failed estimate must not block recovery of the dispatch switches.
            return null;
        }
    }
}
