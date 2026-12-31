using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public sealed class EfSettingsStore(IDbContextFactory<RefTestManagementContext> factory, SettingsBaseline baseline,
    SettingsHostStore? hosts = null) : IReviewedSettingsStore, ISettingsQueueReader
{
    private static readonly (JobType Type, SettingId Id)[] DispatchQueues =
    [
        (JobType.InvitationEmail, SettingId.FeatureDispatchInvitations),
        (JobType.ResultEmail, SettingId.FeatureDispatchResults),
        (JobType.ApprovalNotificationEmail, SettingId.FeatureDispatchApproverNotices),
        (JobType.ApprovalDecisionEmail, SettingId.FeatureDispatchDecisionNotices),
        (JobType.ReportEmail, SettingId.FeatureDispatchReports)
    ];

    public async Task<IReadOnlyList<FeatureQueueCount>> ReadQueueCountsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var mail = DispatchQueues.Select(item => item.Type).ToArray();
        // One grouped query. No payload, attempt, recipient or delivery identifiers are materialized.
        var counts = await db.Jobs.AsNoTracking()
            .Where(j => (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing) && mail.Contains(j.JobType))
            .GroupBy(j => j.JobType)
            .Select(g => new
            {
                Type = g.Key,
                Pending = g.Count(j => j.Status == JobStatus.Pending && j.Disposition != JobDisposition.Held),
                Held = g.Count(j => j.Status == JobStatus.Pending && j.Disposition == JobDisposition.Held),
                Processing = g.Count(j => j.Status == JobStatus.Processing)
            })
            .ToDictionaryAsync(row => row.Type, ct);
        return DispatchQueues.Select(item => counts.TryGetValue(item.Type, out var row)
            ? new FeatureQueueCount(item.Id, row.Pending, row.Held, row.Processing)
            : new FeatureQueueCount(item.Id, 0, 0, 0)).ToArray();
    }

    private static readonly JsonSerializerOptions Format = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<SettingId>(allowIntegerValues: false),
            new JsonStringEnumConverter<PublicationMode>(allowIntegerValues: false)
        }
    };

    public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return Decode(await db.ApplicationSettings.AsNoTracking().SingleOrDefaultAsync(ct));
    }

    private SettingsSnapshot Decode(ApplicationSettings? row)
    {
        var empty = SettingsResolver.Resolve(baseline, 0, ImmutableDictionary<SettingId, SettingValue>.Empty);
        if (row is null)
            return empty;
        if (row.Id != ApplicationSettings.Stream || row.FormatVersion != 1 || row.Revision <= 0 ||
            row.LastReportPauseRevision < 0 || row.LastReportPauseRevision > row.Revision ||
            row.Payload is not { Length: > 0 and <= ApplicationSettings.MaximumPayloadLength })
            throw new SettingsValidationException("CORRUPT");
        try
        {
            var records = JsonSerializer.Deserialize<SettingsChange[]>(row.Payload, Format);
            // Format 1 is written only here. Reject noncanonical enum spellings (including comma
            // combinations accepted by the enum converter) and duplicate keys even if values match.
            if (records == null || records.Any(x => x?.Value == null) ||
                records.Select(x => x.Id).Distinct().Count() != records.Length ||
                JsonSerializer.Serialize(records, Format) != row.Payload)
                throw new SettingsValidationException("CORRUPT");
            return SettingsResolver.Resolve(baseline, row.Revision,
                records.ToImmutableDictionary(x => x.Id, x => x.Value!)) with
            {
                LastReportPauseRevision = row.LastReportPauseRevision
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or SettingsValidationException)
        {
            // Provider and deserialization exceptions could include parts of a malformed stored value.
            throw new SettingsValidationException("CORRUPT");
        }
    }

    public Task<SettingsSnapshot> CommitAsync(long expectedRevision,
        IReadOnlyList<SettingsChange> changes, CancellationToken ct) =>
        CommitCoreAsync(expectedRevision, changes, null, ct);

    public Task<SettingsSnapshot> CommitReviewedAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
        Func<SettingsSnapshot, SettingsSnapshot, CancellationToken, Task> review, CancellationToken ct) =>
        CommitCoreAsync(expectedRevision, changes, review ?? throw new ArgumentNullException(nameof(review)), ct);

    private async Task<SettingsSnapshot> CommitCoreAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
        Func<SettingsSnapshot, SettingsSnapshot, CancellationToken, Task>? review, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.ApplicationSettings.SingleOrDefaultAsync(ct);
        var current = Decode(row);
        if (expectedRevision != current.Revision)
            throw new SettingsValidationException("STALE");

        if (hosts != null && !(await hosts.StatusAsync(current, ct)).CanEdit)
            throw new SettingsValidationException("HOSTS");
        var next = SettingsResolver.Apply(current, changes) with
        {
            LastReportPauseRevision = current.LastReportPauseRevision
        };
        if (review is not null)
            await review(current, next, ct);
        ct.ThrowIfCancellationRequested();
        var differences = SettingsCommit.Differences(current, next);
        if (differences.Count == 0)
            return current;

        if (row is null)
        {
            row = new ApplicationSettings();
            db.ApplicationSettings.Add(row);
        }
        var records = next.Overrides.OrderBy(x => x.Key).Select(x => new SettingsChange(x.Key, x.Value));
        var payload = JsonSerializer.Serialize(records, Format);
        if (payload.Length > ApplicationSettings.MaximumPayloadLength)
            throw new SettingsValidationException("PAYLOAD_TOO_LARGE");
        row.Replace(payload, differences, SettingsCommit.PausesReports(current, next));
        try
        {
            // The interceptor stages the domain event in this same atomic save. A competing initial
            // insert may violate the aggregate key or the audit stream key before the revision check.
            // A provider can batch both statements into a single command without guaranteeing
            // rollback of the first statement if the audit INSERT fails (MySQL).
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
            await db.SaveChangesAsync(ct);
            return next with { Revision = row.Revision, LastReportPauseRevision = row.LastReportPauseRevision };
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SettingsValidationException("STALE");
        }
        catch (DbUpdateException)
        {
            if ((await ReadAsync(ct)).Revision != expectedRevision)
                throw new SettingsValidationException("STALE");
            throw;
        }
    }
}
