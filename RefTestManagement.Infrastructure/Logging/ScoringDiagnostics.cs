using System.Diagnostics;
using System.Diagnostics.Metrics;
using Handball.Belgium.RefTestManagement.Domain.Jobs;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Logging;

/// <summary>Correlate the API and worker without putting identifiers into metric labels.</summary>
public static class ScoringDiagnostics
{
    private const string Name = "RefTest.Scoring";
    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("reftest.scoring.events");

    public static Activity? StartClaim(Job claim, string source)
    {
        var activity = Source.StartActivity("scoring.claim");
        activity?.SetTag("job.id", claim.Id.ToString("N"));
        activity?.SetTag("claim.version", claim.Version);
        activity?.SetTag("claim.source", source);
        activity?.SetTag("claim.attempt", claim.Attempts + 1);
        Record(source == "api" ? "reserved" : claim.Attempts == 0 ? "claimed" : "recovered");
        return activity;
    }

    public static void Record(string stage)
    {
        Events.Add(1, new KeyValuePair<string, object?>("stage", stage));
        if (Activity.Current is { IsAllDataRequested: true } activity && activity.Source == Source)
            activity.AddEvent(new ActivityEvent(stage));
    }
}
