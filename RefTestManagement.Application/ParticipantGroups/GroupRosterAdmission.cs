using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

/// <summary>Definite refusals only. Neither an identity nor a membership reference is a client error detail.</summary>
public sealed class GroupRosterException(string code, IReadOnlyList<RosterProblem>? problems = null) : Exception(code)
{
    public const string Stale = "GROUP_SELECTION_STALE";
    public const string Unavailable = "GROUP_SELECTION_UNAVAILABLE";
    public const string ReviewRequired = "ROSTER_REVIEW_REQUIRED";

    public string Code { get; } = code;
    public IReadOnlyList<RosterProblem> Problems { get; } = code == ReviewRequired ? problems ?? [] : [];
}

/// <summary>Applies exclusively to a first creation with one or more reusable sources.</summary>
internal static class GroupRosterAdmission
{
    internal static async Task PrepareAsync(object work, GroupRosterSelection selection,
        IReadOnlyList<RefTestParticipant> participants, IReadOnlyList<Guid>? keys, bool requiresApproval,
        SettingsValues reviewed, ISettingsReader? settingsReader, Func<CancellationToken, Task<ParticipantGroupAccess>>? authorize,
        Action<SettingsValues> requireCreation, CancellationToken ct)
    {
        if (work is not IGroupRosterAdmission guard || authorize is null || settingsReader is null)
            throw new GroupRosterException(GroupRosterException.Unavailable);

        var purpose = keys is null ? ParticipantGroupPurpose.Standalone : ParticipantGroupPurpose.Session;
        async Task CheckAsync(SettingsValues values, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var access = await authorize(token);
            token.ThrowIfCancellationRequested();
            access.Require(purpose, values.Features);
            // Never use an approval exemption that has been revoked since preparation.
            if (access.NeedsApproval && !requiresApproval)
                throw new GroupRosterException(GroupRosterException.Unavailable);
        }

        async Task ReauthorizeAsync(CancellationToken token)
        {
            try
            {
                var current = (await settingsReader.ReadAsync(token)).Values;
                await CheckAsync(current, token);
                requireCreation(current);
                if (requiresApproval && reviewed.Features.Available(SettingId.FeatureNotifyApprovers) !=
                    current.Features.Available(SettingId.FeatureNotifyApprovers))
                    throw new GroupRosterException(GroupRosterException.Unavailable);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                throw new GroupRosterException(GroupRosterException.Unavailable);
            }
        }

        try
        {
            await CheckAsync(reviewed, ct);
            var problems = selection.Review(participants, keys);
            if (!problems.IsEmpty)
                throw new GroupRosterException(GroupRosterException.ReviewRequired, problems);
            await guard.PrepareGroupRosterAsync(selection, ReauthorizeAsync, ct);
        }
        catch (Exception ex) when (ex is not GroupRosterException && !ct.IsCancellationRequested)
        {
            throw new GroupRosterException(GroupRosterException.Unavailable);
        }
    }
}
