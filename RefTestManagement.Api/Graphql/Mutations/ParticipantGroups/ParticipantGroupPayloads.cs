namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups;

/// <summary>Maintenance only returns a group reference. Re-read the current authorized page after a write.</summary>
public sealed record CreateParticipantGroupPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record RenameParticipantGroupPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record RetireParticipantGroupPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record AddParticipantGroupMemberPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record CorrectParticipantGroupMemberPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record RemoveParticipantGroupMemberPayload(Guid? Id, string? Version, string? ErrorCode);
public sealed record RenewParticipantGroupMemberPayload(Guid? Id, string? Version, string? ErrorCode);
