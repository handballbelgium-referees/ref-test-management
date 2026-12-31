using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Settings;

/// <summary>One revision stream per installation. Even a reset of the last override advances it.</summary>
public sealed class ApplicationSettings : IHasDomainEvents
{
    public const int MaximumPayloadLength = 8192;
    public static readonly Guid Stream = new("bc8e5c16-755b-42ec-8dcb-92ac09307079");
    private readonly List<IDomainEvent> _events = [];
    public Guid Id { get; private set; } = Stream;
    public long Revision { get; private set; }
    /// <summary>Reports requested before this revision are obsolete even after a rapid pause and resume.</summary>
    public long LastReportPauseRevision { get; private set; }
    public int FormatVersion { get; private set; } = 1;
    public string Payload { get; private set; } = "[]";
    public IReadOnlyList<IDomainEvent> DomainEvents => _events;
    public void ClearDomainEvents() => _events.Clear();

    public void Replace(string payload, IReadOnlyList<SettingDifference> changes, bool pausedReports = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(payload);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, MaximumPayloadLength, nameof(payload));
        if (changes.Count == 0)
            throw new ArgumentException("Expected a change.", nameof(changes));
        Payload = payload;
        Revision = checked(Revision + 1);
        if (pausedReports)
            LastReportPauseRevision = Revision;
        _events.Add(new ApplicationSettingsChanged(Revision, changes));
    }
}
