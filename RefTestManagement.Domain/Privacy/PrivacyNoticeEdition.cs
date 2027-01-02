using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Privacy;

/// <summary>One reviewed, immutable public document in all supported languages.</summary>
public sealed class PrivacyNoticeEdition : IHasDomainEvents
{
    private readonly List<IDomainEvent> _events = [];
    private PrivacyNoticeEdition() { }

    public Guid Id { get; private set; }
    public string NoticeVersion { get; private set; } = null!;
    public DateOnly EffectiveDate { get; private set; }
    public DateTime EffectiveAtUtc { get; private set; }
    public string Document { get; private set; } = null!;
    public string Digest { get; private set; } = null!;
    public IReadOnlyList<IDomainEvent> DomainEvents => _events.AsReadOnly();
    public void ClearDomainEvents() => _events.Clear();

    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > 32 || !char.IsAsciiLetterOrDigit(version[0]) ||
            version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Expected a URL-safe notice version.", nameof(version));

        return version.ToLowerInvariant();
    }

    public static PrivacyNoticeEdition Publish(string version, DateOnly effectiveDate, DateTime effectiveAtUtc,
        string document, string digest, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(document) || document.Length > 512_000)
            throw new ArgumentException("Invalid notice document.", nameof(document));
        if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitUpper))
            throw new ArgumentException("Invalid notice digest.", nameof(digest));
        if (effectiveDate == default || effectiveAtUtc.Kind != DateTimeKind.Utc || nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Expected a calendar date and UTC timestamps.");

        var edition = new PrivacyNoticeEdition
        {
            Id = Guid.NewGuid(), NoticeVersion = NormalizeVersion(version), EffectiveDate = effectiveDate,
            EffectiveAtUtc = effectiveAtUtc, Document = document, Digest = digest
        };
        edition._events.Add(new Published(edition.Id, edition.NoticeVersion, effectiveDate) { OccurredAt = nowUtc });
        return edition;
    }

    private sealed record Published(Guid EditionId, string NoticeVersion, DateOnly EffectiveDate) : DomainEventBase
    {
        public override string ActionName => "PrivacyNoticePublished";
        public override object GetChanges() => new { editionId = EditionId, noticeVersion = NoticeVersion, effectiveDate = EffectiveDate };
    }
}
