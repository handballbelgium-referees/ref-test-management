using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>One isolated unit of work per operation, including the domain event in each atomic save.</summary>
public sealed class EfRefTestTemplateStore(IDbContextFactory<RefTestManagementContext> factory) : IRefTestTemplateStore
{
    public async Task<TemplatePage> ListAsync(string? search, int offset, int limit, CancellationToken cancellationToken)
    {
        if (offset is < 0 or > int.MaxValue - 50) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit));
        var term = RefTestTemplate.NormalizeSearch(search ?? string.Empty);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var active = db.RefTestTemplates.AsNoTracking().Where(t => t.RetiredAtUtc == null);
        if (term.Length > 0) active = active.Where(t => t.SearchName.Contains(term));

        // Project before materializing so even a future document format can be listed safely.
        var items = await active.OrderBy(t => t.SearchName).ThenBy(t => t.Id)
            .Skip(offset).Take(limit + 1)
            .Select(t => new TemplateSummary(t.Id, t.Name, t.Version, t.UpdatedAtUtc))
            .ToListAsync(cancellationToken);
        var hasMore = items.Count > limit;
        if (hasMore) items.RemoveAt(limit);
        return new TemplatePage(items, hasMore);
    }

    public async Task<RefTestTemplate?> ReadAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.RefTestTemplates.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == id && t.RetiredAtUtc == null, cancellationToken);
    }

    public async Task<RefTestTemplate> CreateAsync(RefTestTemplate template, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.DomainEvents is not [RefTestTemplateCreatedEvent])
            throw new InvalidOperationException("Only a new template can be inserted.");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.RefTestTemplates.Add(template);
        await SaveAsync(db, template, null, cancellationToken);
        return template;
    }

    public Task<RefTestTemplate> UpdateAsync(Guid id, long expectedVersion, string name,
        ReusableExamConfiguration configuration, DateTime nowUtc, CancellationToken cancellationToken) =>
        ChangeAsync(id, expectedVersion, template => template.Update(name, configuration, nowUtc), cancellationToken);

    public Task<RefTestTemplate> RetireAsync(Guid id, long expectedVersion, DateTime nowUtc,
        CancellationToken cancellationToken) =>
        ChangeAsync(id, expectedVersion, template => template.Retire(nowUtc), cancellationToken);

    private async Task<RefTestTemplate> ChangeAsync(Guid id, long expectedVersion, Func<RefTestTemplate, bool> change,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var template = await db.RefTestTemplates.SingleOrDefaultAsync(t => t.Id == id && t.RetiredAtUtc == null, ct)
            ?? throw new TemplateStoreException("TEMPLATE_NOT_FOUND");
        if (template.Version != expectedVersion) throw new TemplateStoreException("TEMPLATE_CONFLICT");
        if (change(template)) await SaveAsync(db, template, expectedVersion, ct);
        return template;
    }

    private async Task SaveAsync(RefTestManagementContext db, RefTestTemplate template, long? expectedVersion,
        CancellationToken ct)
    {
        // A provider can batch both statements. Even an audit insertion failure must roll back the aggregate.
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TemplateStoreException("TEMPLATE_CONFLICT");
        }
        catch (DbUpdateException)
        {
            // A racing audit insert can hit stream uniqueness before the versioned update runs.
            // Confirm the conflict from committed state without interpreting provider exception text.
            ct.ThrowIfCancellationRequested();
            await using var check = await factory.CreateDbContextAsync(ct);
            var stored = check.RefTestTemplates.AsNoTracking();
            var current = await stored.Where(t => t.Id == template.Id).Select(t => (long?)t.Version).SingleOrDefaultAsync(ct);
            if (current != expectedVersion) throw new TemplateStoreException("TEMPLATE_CONFLICT");
            if (template.RetiredAtUtc == null &&
                await stored.AnyAsync(t => t.Id != template.Id && t.NameKey == template.NameKey, ct))
                throw new TemplateStoreException("TEMPLATE_NAME_TAKEN");
            throw;
        }
    }
}
