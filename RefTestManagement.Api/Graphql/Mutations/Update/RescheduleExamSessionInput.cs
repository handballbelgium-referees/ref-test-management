using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;

/// <summary>Review or confirm a sitting's defaults and all eligible attempts, across all roster pages.</summary>
public sealed record RescheduleExamSessionInput(
    Guid Id,
    long ExpectedVersion,
    RefTestScheduleInput Schedule,
    [GraphQLDescription("Omit to review without saving. Return the fingerprint from that review to confirm.")]
    string? PreviewFingerprint = null,
    bool AcknowledgeReopening = false);
