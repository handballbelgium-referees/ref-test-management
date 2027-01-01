using System.Security.Cryptography;
using System.Text;
using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

/// <summary>Shared reusable choices. An issued exam has no dependency on this record.</summary>
public sealed class RefTestTemplate : IHasDomainEvents
{
    public const int MaximumNameLength = 100;
    public const int NameKeyLength = 66;

    private readonly List<IDomainEvent> _events = [];
    private string _document = null!;

    private RefTestTemplate() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string SearchName { get; private set; } = null!;
    public string NameKey { get; private set; } = null!;
    // Keep materialization lazy so a newer or damaged document can still be listed and retired.
    public ReusableExamConfiguration Configuration => ReusableExamConfiguration.Deserialize(_document);
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? RetiredAtUtc { get; private set; }
    public long Version { get; private set; } = 1;
    public IReadOnlyList<IDomainEvent> DomainEvents => _events;
    public void ClearDomainEvents() => _events.Clear();

    public static RefTestTemplate Create(string name, ReusableExamConfiguration configuration, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        RequireUtc(nowUtc);
        var template = new RefTestTemplate
        {
            Id = Guid.NewGuid(),
            _document = configuration.Serialize(),
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };
        template.SetName(NormalizeName(name));
        template._events.Add(new RefTestTemplateCreatedEvent(template.Id, template.Version) { OccurredAt = nowUtc });
        return template;
    }

    /// <summary>A draft can retain this immutable value even after a later update or retirement.</summary>
    public ReusableExamConfiguration ForDraft()
    {
        RequireActive();
        return Configuration;
    }

    /// <summary>Replace a reviewed version. Reapplying identical choices changes neither time nor revision.</summary>
    public bool Update(string name, ReusableExamConfiguration configuration, DateTime nowUtc)
    {
        RequireActive();
        ArgumentNullException.ThrowIfNull(configuration);
        RequireUtc(nowUtc);
        var normalized = NormalizeName(name);
        var fields = RefTestTemplateUpdatedEvent.ChangedFields(Name != normalized, Configuration, configuration);
        if (fields.IsEmpty) return false;

        var document = configuration.Serialize();
        Version = checked(Version + 1);
        if (Name != normalized) SetName(normalized);
        _document = document;
        UpdatedAtUtc = nowUtc;
        _events.Add(new RefTestTemplateUpdatedEvent(Id, Version, fields) { OccurredAt = nowUtc });
        return true;
    }

    /// <summary>Release the active name without depending on the validity of the saved question selection.</summary>
    public bool Retire(DateTime nowUtc)
    {
        RequireUtc(nowUtc);
        if (RetiredAtUtc.HasValue) return false;

        Version = checked(Version + 1);
        RetiredAtUtc = UpdatedAtUtc = nowUtc;
        NameKey = $"R:{Id:N}";
        _events.Add(new RefTestTemplateRetiredEvent(Id, Version) { OccurredAt = nowUtc });
        return true;
    }

    public static string NormalizeName(string name)
    {
        var normalized = NormalizeText(name);
        if (normalized.Length == 0) throw new ArgumentException("A template name is required.", nameof(name));
        return normalized;
    }

    /// <summary>Use the same canonical case for a literal search term and the stored search column.</summary>
    public static string NormalizeSearch(string value) => NormalizeText(value).ToUpperInvariant().Normalize();

    private static string NormalizeText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Any(char.IsControl))
            throw new ArgumentException("Control characters are not allowed in a template name.", nameof(value));
        var normalized = value.Trim().Normalize();
        if (normalized.Length > MaximumNameLength)
            throw new ArgumentException("The template name is too long.", nameof(value));
        return normalized;
    }

    private void SetName(string normalized)
    {
        Name = normalized;
        SearchName = NormalizeSearch(normalized);
        // A fixed alphabet keeps the unique index independent of the database's accent and case collation.
        NameKey = "A:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SearchName)));
    }

    private void RequireActive()
    {
        if (RetiredAtUtc.HasValue) throw new InvalidOperationException("The template has been retired.");
    }

    private static void RequireUtc(DateTime nowUtc)
    {
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("A UTC timestamp is required.", nameof(nowUtc));
    }
}
