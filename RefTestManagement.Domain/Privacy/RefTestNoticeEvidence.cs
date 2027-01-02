using System.Globalization;
using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Privacy;

public enum NoticePurpose { Confirmation = 1, Acknowledgement = 2 }

/// <summary>Only the owning attempt raises audit events. Never audit the replay identifier or a row diff.</summary>
public sealed class RefTestNoticeEvidence : IHasDomainEvents
{
    private RefTestNoticeEvidence() { }

    public Guid Id { get; private set; }
    public Guid RefTestId { get; private set; }
    public Guid EditionId { get; private set; }
    public string Language { get; private set; } = null!;
    public NoticePurpose Purpose { get; private set; }
    public long? OfferedRevision { get; private set; }
    public string ReplayKey { get; private set; } = null!;
    public DateTime AcceptedAtUtc { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }
    public long Version { get; private set; } = 1;
    public IReadOnlyList<IDomainEvent> DomainEvents => Array.Empty<IDomainEvent>();
    public void ClearDomainEvents() { }

    public static RefTestNoticeEvidence Record(Guid refTestId, Guid editionId, string language,
        NoticePurpose purpose, long offeredRevision, DateTime acceptedAtUtc)
    {
        if (refTestId == Guid.Empty || editionId == Guid.Empty || offeredRevision <= 0 ||
            acceptedAtUtc.Kind != DateTimeKind.Utc || !Enum.IsDefined(purpose))
            throw new ArgumentException("Invalid notice evidence.");
        if (language is not ("en" or "fr" or "nl" or "de"))
            throw new ArgumentException("Unsupported notice language.", nameof(language));

        return new RefTestNoticeEvidence
        {
            Id = Guid.NewGuid(), RefTestId = refTestId, EditionId = editionId, Language = language,
            Purpose = purpose, OfferedRevision = offeredRevision, AcceptedAtUtc = acceptedAtUtc,
            // A competing confirmation in another language cannot win the same offered state.
            ReplayKey = purpose == NoticePurpose.Confirmation
                ? "c:" + offeredRevision.ToString(CultureInfo.InvariantCulture)
                : $"a:{editionId:N}:{language}"
        };
    }

    public void BindStart(DateTime startedAtUtc)
    {
        if (Purpose != NoticePurpose.Confirmation || StartedAtUtc.HasValue || startedAtUtc.Kind != DateTimeKind.Utc ||
            startedAtUtc < AcceptedAtUtc || !OfferedRevision.HasValue)
            throw new InvalidOperationException("This confirmation cannot be bound to a start.");

        StartedAtUtc = startedAtUtc;
    }

    /// <summary>Retain the winning proof without a reusable offer or replay key.</summary>
    public void Anonymize()
    {
        if (StartedAtUtc is null)
            throw new InvalidOperationException("Unbound evidence must be removed.");
        OfferedRevision = null;
        ReplayKey = $"x:{Id:N}";
    }
}
