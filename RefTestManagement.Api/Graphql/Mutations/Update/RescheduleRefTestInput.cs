using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;

/// <summary>Review an individual window, then confirm the same proposal against the reviewed version.</summary>
public sealed record RescheduleRefTestInput(
    [property: ID<RefTestDto>] Guid Id,
    long ExpectedVersion,
    RefTestScheduleInput Schedule,
    [GraphQLDescription("Omit to review without saving. Return the fingerprint from that review to confirm.")]
    string? PreviewFingerprint = null,
    bool AcknowledgeReopening = false);
