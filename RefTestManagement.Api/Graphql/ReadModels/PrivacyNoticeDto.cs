using Handball.Belgium.RefTestManagement.Application.Privacy;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public sealed record PrivacyNoticeDto(
    string ControllerName,
    string ControllerAddress,
    string ContactEmail,
    string NoticeVersion,
    DateOnly NoticeEffectiveDate,
    int RetentionYears,
    string Revision,
    string CurrentRevision,
    bool Superseded,
    int Format,
    DateTime ServerTimeUtc,
    DateTime RefreshAtUtc,
    PrivacyNoticeDocument Document);
