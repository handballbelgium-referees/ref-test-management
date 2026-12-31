using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

/// <summary>
/// Immutable result of an authorized manual release. Compare digests of the caller and canonical
/// request after rechecking permissions. Never retain a preview credential or a participant list.
/// </summary>
public sealed class PublicationReceipt : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    private PublicationReceipt() { }

    public PublicationReceipt(Guid requestId, string actorHash, string intentHash, int scoresReleased,
        int reviewsReleased, int notifications, DateTime committedAtUtc, Guid? targetId = null, long? cycle = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(requestId, Guid.Empty);
        if (!IsDigest(actorHash))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(actorHash));
        if (!IsDigest(intentHash))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(intentHash));
        ArgumentOutOfRangeException.ThrowIfNegative(scoresReleased);
        ArgumentOutOfRangeException.ThrowIfNegative(reviewsReleased);
        if (notifications < 0 || notifications > (long)scoresReleased + reviewsReleased)
            throw new ArgumentOutOfRangeException(nameof(notifications));
        if (committedAtUtc == default || committedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentOutOfRangeException(nameof(committedAtUtc));

        RequestId = requestId;
        ActorHash = actorHash;
        IntentHash = intentHash;
        ScoresReleased = scoresReleased;
        ReviewsReleased = reviewsReleased;
        Notifications = notifications;
        CommittedAtUtc = committedAtUtc;
        _domainEvents.Add(new PublicationConfirmedEvent(scoresReleased, reviewsReleased, notifications, targetId, cycle)
            { OccurredAt = committedAtUtc });
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid RequestId { get; private set; }
    public string ActorHash { get; private set; } = null!;
    public string IntentHash { get; private set; } = null!;
    public int ScoresReleased { get; private set; }
    public int ReviewsReleased { get; private set; }
    public int Notifications { get; private set; }
    public DateTime CommittedAtUtc { get; private set; }

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();

    public bool Matches(string actorHash, string intentHash) =>
        string.Equals(ActorHash, actorHash, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(IntentHash, intentHash, StringComparison.OrdinalIgnoreCase);

    private static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
