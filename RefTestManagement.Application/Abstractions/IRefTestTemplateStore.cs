using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public sealed record TemplateSummary(Guid Id, string Name, long Version, DateTime UpdatedAtUtc);

public sealed record TemplatePage(IReadOnlyList<TemplateSummary> Items, bool HasMore);

/// <summary>Expected template conflicts carry only a stable application code.</summary>
public sealed class TemplateStoreException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Active shared configurations. Each write checks the reviewed version and saves its own audit event.</summary>
public interface IRefTestTemplateStore
{
    Task<TemplatePage> ListAsync(string? search, int offset, int limit, CancellationToken cancellationToken);
    Task<RefTestTemplate?> ReadAsync(Guid id, CancellationToken cancellationToken);
    Task<RefTestTemplate> CreateAsync(RefTestTemplate template, CancellationToken cancellationToken);
    Task<RefTestTemplate> UpdateAsync(Guid id, long expectedVersion, string name,
        ReusableExamConfiguration configuration, DateTime nowUtc, CancellationToken cancellationToken);
    Task<RefTestTemplate> RetireAsync(Guid id, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken);
}
