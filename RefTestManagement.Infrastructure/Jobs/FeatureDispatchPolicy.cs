using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Dispatch controls apply to provider handoff, independently of admission and recovery.</summary>
public static class FeatureDispatchPolicy
{
    public static SettingId? DispatchSetting(JobType type) => type switch
    {
        JobType.InvitationEmail => SettingId.FeatureDispatchInvitations,
        JobType.ResultEmail => SettingId.FeatureDispatchResults,
        JobType.ReportEmail => SettingId.FeatureDispatchReports,
        JobType.ApprovalNotificationEmail => SettingId.FeatureDispatchApproverNotices,
        JobType.ApprovalDecisionEmail => SettingId.FeatureDispatchDecisionNotices,
        JobType.RefTestExpiration or JobType.PersonalDataExportChallengeEmail
            or JobType.PersonalDataExportDeliveryEmail or JobType.PrivacyWithdrawalChallengeEmail
            or JobType.PrivacyWithdrawalBatch => null,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>A poll partitions work only. It never grants permission to send.</summary>
    public static async Task<JobType[]> PausedAsync(FeatureAccess? features, CancellationToken ct)
    {
        var current = features is null ? null : await features.TryReadAsync(ct);
        return Enum.GetValues<JobType>().Where(type => DispatchSetting(type) is { } id &&
            current?.Values.Features.Available(id) != true).ToArray();
    }

    /// <summary>
    /// Check after eligibility and again immediately before each optional handoff. A denial
    /// leaves an explicit outcome on the claim for the worker to save without a failed attempt.
    /// </summary>
    public static async Task<bool> AllowAsync(Job job, FeatureAccess? features, DateTime now, CancellationToken ct,
        ReportEmailPayload? report = null)
    {
        ct.ThrowIfCancellationRequested();
        if (job.Status is not (JobStatus.Pending or JobStatus.Processing))
            return false;
        if (DispatchSetting(job.JobType) is not { } id)
            return true;

        var current = features is null ? null : await features.TryReadAsync(ct);
        if (job.JobType == JobType.ReportEmail && current is not null)
        {
            // Legacy jobs requested both files and predate any recorded pause. A later addition
            // to the available formats is harmless, but a removed attachment requires review.
            var requested = report?.Formats ?? ReportFormats.Both;
            var revision = report?.SettingsRevision ?? 0;
            if (!current.Values.Features.Available(id) || revision > current.Revision ||
                current.LastReportPauseRevision > 0 && revision <= current.LastReportPauseRevision ||
                (ReportEmailPayload.EnabledFormats(current.Values.Features) & requested) != requested)
            {
                job.RetireDelivery(JobDisposition.ReissueRequired, now);
                return false;
            }
        }

        // A category might resume midway through the separate bounded maintenance pass.
        // Only the ordinary batch may dispatch, so normal throughput still applies on resume.
        if (job.IsDispatchMaintenance || current?.Values.Features.Available(id) != true)
        {
            job.Hold(now.AddMinutes(1));
            return false;
        }

        job.ResumeDelivery();
        return true;
    }
}
