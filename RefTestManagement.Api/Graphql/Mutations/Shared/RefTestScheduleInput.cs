using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Organizer-selected wall times with explicit offsets in a single IANA zone.</summary>
public sealed record RefTestScheduleInput(
    InvitationMode Mode,
    string TimeZoneId,
    [GraphQLDescription("Omit to open at confirmation. Supply a zoned date and time with its explicit offset otherwise.")]
    DateTimeOffset? OpensAt = null,
    [GraphQLDescription("Use only for scheduled delivery. The invitation must be due at or before opening.")]
    DateTimeOffset? InvitationAt = null,
    [GraphQLDescription("Exclusive last-start deadline. A participant who starts earlier keeps their full timer.")]
    DateTimeOffset? StartBefore = null,
    [GraphQLDescription("Elapsed validity from opening, instead of a fixed deadline. Creation can use the configured default.")]
    TimeSpan? Validity = null)
{
    internal RefTestScheduleRequest ToRequest() =>
        new(Mode, TimeZoneId, OpensAt, InvitationAt, StartBefore, Validity);
}
