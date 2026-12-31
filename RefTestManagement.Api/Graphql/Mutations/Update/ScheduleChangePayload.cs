using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;

/// <summary>Schedule review or confirmation, without disclosing any roster or grade data.</summary>
public sealed record ScheduleChangePayload(
    string? ErrorCode,
    string? PreviewFingerprint,
    StaffScheduleDto? Previous,
    StaffScheduleDto? Proposed,
    int AffectedCount,
    [property: GraphQLDescription("Affected participants with delivered invitations. Notify them of the new times.")]
    int DeliveredCount,
    int ExcludedCount,
    bool IsOverride,
    bool Applied,
    [property: GraphQLDescription("The change committed but a refresh notification failed. Reload the affected views.")]
    bool RefreshFailed,
    bool ReopeningRequired,
    bool AnswerKeyExposed)
{
    internal static ScheduleChangePayload From(ScheduleChangeResult result) =>
        new(result.ErrorCode, result.PreviewFingerprint,
            result.LegacyPrevious != null ? StaffScheduleDto.From(result.LegacyPrevious) :
                result.Previous is null ? null : StaffScheduleDto.From(result.Previous),
            result.Proposed is null ? null : StaffScheduleDto.From(result.Proposed),
            result.AffectedCount, result.DeliveredCount, result.ExcludedCount,
            result.IsOverride, result.Applied, result.RefreshFailed, result.ReopeningRequired, result.AnswerKeyExposed);
}
