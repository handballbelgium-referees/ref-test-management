using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.RefTestTemplates;

/// <summary>Only confirmed writes return identity and version. No protected values are echoed.</summary>
public sealed record CreateRefTestTemplatePayload(Guid? Id, string? Version, string? ErrorCode,
    IReadOnlyList<RefTestTemplateProblem> Problems);

public sealed record UpdateRefTestTemplatePayload(Guid? Id, string? Version, string? ErrorCode,
    IReadOnlyList<RefTestTemplateProblem> Problems);

public sealed record RetireRefTestTemplatePayload(Guid? Id, string? Version, string? ErrorCode,
    IReadOnlyList<RefTestTemplateProblem> Problems);
