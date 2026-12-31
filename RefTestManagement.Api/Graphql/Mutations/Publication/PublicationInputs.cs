using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Publication;

/// <summary>Confirm the reviewed completion. The server determines its identity and release time.</summary>
public sealed record PublishRefTestResultsInput(
    [property: ID<RefTestDto>] Guid Id, ReleaseAction Action, Guid RequestId, string Fingerprint);

/// <summary>The fingerprint binds the complete eligible roster, including entries outside the displayed page.</summary>
public sealed record PublishExamSessionResultsInput(
    Guid Id, ReleaseAction Action, Guid RequestId, string Fingerprint);
