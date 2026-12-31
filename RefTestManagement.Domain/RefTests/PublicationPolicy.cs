using System.Text.Json.Serialization;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum PublicationMode { Immediate = 1, Manual, SessionClose }
public enum PublicationOrigin { Default = 1, Override, Upgrade }

/// <summary>Reusable choices only. A draft can never supply a release time or an actor.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublicationRules(PublicationMode Score, PublicationMode Review)
{
    public bool IsValid(bool inSession) =>
        Enum.IsDefined(Score) && Enum.IsDefined(Review) &&
        (inSession
            ? Review != PublicationMode.Immediate
            : Score != PublicationMode.SessionClose && Review != PublicationMode.SessionClose &&
              (Review != PublicationMode.Immediate || Score == PublicationMode.Immediate));
}

/// <summary>Immutable policy shared by all children of a confirmed sitting, including late retries.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublicationPolicy
{
    [JsonConstructor]
    public PublicationPolicy(PublicationRules rules, bool inSession, PublicationOrigin origin,
        DateTime frozenAtUtc, int revision)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (!rules.IsValid(inSession) || !Enum.IsDefined(origin) || revision != 1 ||
            frozenAtUtc == default || frozenAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Invalid publication policy.");
        Rules = rules;
        InSession = inSession;
        Origin = origin;
        FrozenAtUtc = frozenAtUtc;
        Revision = revision;
    }

    public PublicationRules Rules { get; }
    public bool InSession { get; }
    public PublicationOrigin Origin { get; }
    public DateTime FrozenAtUtc { get; }
    public int Revision { get; }
}
