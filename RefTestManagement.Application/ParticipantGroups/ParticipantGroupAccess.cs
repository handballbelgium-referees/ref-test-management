using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

public enum ParticipantGroupPurpose { Maintenance, Standalone, Session }

/// <summary>One live decision. Neither a score grant nor management confers creation rights.</summary>
public sealed record ParticipantGroupAccess(bool View, bool Edit, bool Create, bool CreateSession, bool NeedsApproval)
{
    public void Require(ParticipantGroupPurpose purpose, FeatureSelection features)
    {
        if (!View) throw new ParticipantGroupException("GROUP_FORBIDDEN");
        switch (purpose)
        {
            case ParticipantGroupPurpose.Maintenance when Edit:
                FeatureAccess.Require(features, FeatureManageParticipantGroups);
                break;
            case ParticipantGroupPurpose.Standalone when Create:
            case ParticipantGroupPurpose.Session when Create && CreateSession:
                FeatureAccess.Require(features, FeatureImportParticipantGroups,
                    purpose == ParticipantGroupPurpose.Session ? FeatureCreateSessions : FeatureCreateStandalone);
                if (NeedsApproval) FeatureAccess.Require(features, FeatureSubmitForApproval);
                break;
            default:
                throw new ParticipantGroupException("GROUP_FORBIDDEN");
        }
    }
}
