using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>
/// Removes unrelated third-party identity from RefTest audit events before they are exported.
/// This is purpose-scoped and does not modify the retained audit rows.
/// </summary>
public static class PersonalDataExportAuditSanitizer
{
    private const string RefTestCreatedEventType = "RefTestCreated";
    private const string RefTestDetailsUpdatedEventType = "RefTestDetailsUpdated";
    private const string Accepted = RefTestPrivacyNoticeAcceptedEvent.EventType;
    private const string Acknowledged = RefTestPrivacyNoticeAcknowledgedEvent.EventType;

    private static readonly EmailAddressAttribute EmailAddressValidator = new();
    private static readonly HashSet<string> IdentityChangeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "firstName",
        "lastName",
        "email"
    };
    private static readonly HashSet<string> NameChangeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "firstName",
        "lastName"
    };
    private static readonly HashSet<string> OldIdentityValueFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "old",
        "oldValue"
    };
    private static readonly HashSet<string> ThirdPartyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "creatorName",
        "creatorEmail",
        "approverName",
        "approverEmail",
        "operatorName",
        "operatorEmail",
        "staffName",
        "staffEmail",
        "userName",
        "userEmail",
        "requestedBy",
        "rejectionReason",
        "reason",
        "comment",
        "comments",
        "note",
        "notes"
    };

    private static readonly HashSet<string> SensitiveFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "invitationToken",
        "challengeToken",
        "challengeKey",
        "confirmationKey",
        "verificationKey",
        "key",
        "keyHash",
        "protectedKey",
        "protectedDeliveryKey",
        "password",
        "credential",
        "credentials",
        "secret",
        "answerKey",
        "questionAnswerKey",
        "correctAnswer",
        "correctAnswerId",
        "correctAnswerIds",
        "correctAnswers",
        "wrongQuestionIds",
        "wrongAnswerIds",
        "selectedAnswerIds",
        "isCorrect"
    };

    private static readonly Regex EmailAddressPattern = new(
        @"(?<![A-Z0-9.!#$%&'*+/=?^_`{|}~-])[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Z0-9](?:[A-Z0-9-]*[A-Z0-9])?(?:\.[A-Z0-9](?:[A-Z0-9-]*[A-Z0-9])?)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Returns a safe export projection without changing the stored event.</summary>
    public static PersonalDataExportAuditEventData Sanitize(AuditEvent auditEvent, string participantEmail)
        => Sanitize(auditEvent, participantEmail, auditEvent.Data);

    /// <summary>
    /// Attribute events to the verified owner before filtering details. While anything is held,
    /// even a sibling stream or an unfamiliar historical event can contain a pasted result.
    /// Retain the timeline and verified identity fields, never arbitrary keys or free text.
    /// </summary>
    internal static PersonalDataExportDocumentData ForExport(
        IReadOnlyList<AuditEvent> events, string email, IReadOnlyList<PersonalDataExportRefTestData> records,
        IReadOnlyList<(Guid RefTestId, PersonalDataExportNotice Proof)> notices)
    {
        var history = SanitizeHistory(events, email);
        var unverified = AttachNotices(events, history, notices);
        var streams = history.ToLookup(e => e.StreamId, StringComparer.Ordinal);
        var rows = records.Select(row =>
        {
            var stream = streams[row.Id.ToString()];
            // Older events are not keyed to a completion. A reset can erase the grade from
            // the current row, and a later release belongs only to the replacement attempt.
            var prior = stream.Any(e => e.Type is "RefTestHardReset" or "RefTestSoftReset") ||
                stream.Count(e => e.Type == "RefTestCompleted") > (row.CompletedAt.HasValue ? 1 : 0);
            // Never disclose an unverified choice through the legacy compatibility fields either.
            var hideChoice = unverified[row.Id].Any(n => n.Purpose == NoticePurpose.Confirmation &&
                n.NoticeVersion == row.PrivacyNoticeVersion && n.AcceptedAtUtc == row.PrivacyNoticeAcceptedAt);
            return row with
            {
                PriorResultWithheld = prior,
                NoticeHistoryWithheld = unverified.Contains(row.Id),
                PrivacyNoticeVersion = hideChoice ? null : row.PrivacyNoticeVersion,
                PrivacyNoticeAcceptedAt = hideChoice ? null : row.PrivacyNoticeAcceptedAt
            };
        }).ToList();
        var byStream = rows.ToDictionary(row => row.Id.ToString(), StringComparer.Ordinal);
        var withheld = rows.Any(row => row.RequiresPrivacyFollowUp);

        var safeHistory = history.Select(e =>
        {
            var record = byStream[e.StreamId];
            var type = e.Type switch
            {
                RefTestCreatedEventType or RefTestDetailsUpdatedEventType or "RefTestStarted" or
                Accepted or Acknowledged or "RefTestCompleted" or "RefTestExpired" or "RefTestDeleted" or
                "RefTestApproved" or "RefTestRejected" or "RefTestInvitationSent" or "RefTestResultsSent" or
                "RefTestRevived" or "RefTestTokenRegenerated" or "RefTestSoftReset" or "RefTestHardReset" or
                "RefTestConfigurationUpdated" or "RefTestNotificationSettingsUpdated" or "RefTestTimeExtended" or
                "RefTestScheduleChanged" or "RefTestPublished" or "RefTestPublicationAdopted" => e.Type,
                _ => "RefTest"
            };
            // Even after full publication, an older completion or unrecognized event cannot
            // be bound to the current grant. Only the stored current grade is authoritative.
            if (!withheld && type is not ("RefTest" or "RefTestCompleted" or Accepted or Acknowledged))
                return e;
            return e with
            {
                Type = type,
                ActorName = e.ActorKind == PersonalDataExportActorKind.Participant && e.ActorName.Length != 0
                    ? $"{record.FirstName} {record.LastName}" : e.ActorName,
                Data = e.Notice is null ? IdentityDetails(e, record) : null
            };
        }).ToList();
        return new PersonalDataExportDocumentData(email, rows, safeHistory);
    }

    // The audit stream establishes ownership. An evidence row alone cannot cross a mailbox
    // change. Pair equal-time choices only when the complete group is attributable and agrees
    // with the original versions and languages in offer order. Otherwise use private follow-up.
    private static ILookup<Guid, PersonalDataExportNotice> AttachNotices(
        IReadOnlyList<AuditEvent> events, List<PersonalDataExportAuditEventData> history,
        IReadOnlyList<(Guid RefTestId, PersonalDataExportNotice Proof)> notices)
    {
        var counts = events.Where(e => e.Type is Accepted or Acknowledged)
            .CountBy(e => (e.StreamId, e.Type, e.Timestamp)).ToDictionary();
        var visible = history.Index().Where(e => e.Item.Type is Accepted or Acknowledged)
            .ToLookup(e => (e.Item.StreamId, e.Item.Type, e.Item.Timestamp));
        var omitted = new List<(Guid RefTestId, PersonalDataExportNotice Proof)>();
        foreach (var group in notices.GroupBy(n => (n.RefTestId.ToString(),
                     n.Proof.Purpose == NoticePurpose.Confirmation ? Accepted : Acknowledged, n.Proof.AcceptedAtUtc)))
        {
            var matches = visible[group.Key].ToArray();
            if (matches.Length != group.Count() || matches.Length != counts.GetValueOrDefault(group.Key) ||
                !matches.Zip(group).All(pair => Matches(pair.First.Item, pair.Second.Proof)))
            {
                omitted.AddRange(group);
                continue;
            }

            foreach (var (entry, notice) in matches.Zip(group))
                history[entry.Index] = entry.Item with { Notice = notice.Proof };
        }
        return omitted.ToLookup(n => n.RefTestId, n => n.Proof);

        static bool Matches(PersonalDataExportAuditEventData entry, PersonalDataExportNotice proof) =>
            entry.RedactedAt is null && proof.Language is "en" or "nl" or "fr" or "de" &&
            Enum.IsDefined(proof.Purpose) && ParseObjectData(entry.Data) is { } data &&
            TryGetStringProperty(data, "noticeVersion", out var version) && version == proof.NoticeVersion &&
            TryGetStringProperty(data, "language", out var language) && language == proof.Language;
    }

    private static string? IdentityDetails(PersonalDataExportAuditEventData entry, PersonalDataExportRefTestData record)
    {
        if (entry.Type is not (RefTestCreatedEventType or RefTestDetailsUpdatedEventType or
            "RefTestStarted" or "RefTestPrivacyNoticeAccepted" or "RefTestCompleted") ||
            ParseObjectData(entry.Data) is not { } payload)
            return null;

        var result = new JsonObject();
        foreach (var (name, value) in payload)
        {
            var current = name switch
            {
                "firstName" => record.FirstName,
                "lastName" => record.LastName,
                "email" => record.Email,
                "noticeVersion" => record.PrivacyNoticeVersion,
                _ => null
            };
            if (current is null)
                continue;

            bool Verified(JsonNode? node) =>
                node is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                (text == current || text == AuditPiiRedactor.RedactedValue);

            if (Verified(value))
                result[name] = value!.DeepClone();
            else if (entry.Type == RefTestDetailsUpdatedEventType && value is JsonObject changes)
            {
                var safe = new JsonObject();
                foreach (var key in new[] { "old", "new", "oldValue", "newValue" })
                    if (Verified(changes[key]))
                        safe[key] = changes[key]!.DeepClone();
                if (safe.Count > 0)
                    result[name] = safe;
            }
        }
        return result.Count == 0 ? null : result.ToJsonString();
    }

    /// <summary>
    /// Returns retained events attributable to the participant after replaying RefTest ownership
    /// changes backwards from the verified recipient address. Events in unknown ownership
    /// intervals are omitted.
    /// </summary>
    public static List<PersonalDataExportAuditEventData> SanitizeHistory(
        IEnumerable<AuditEvent> auditEvents,
        string participantEmail)
    {
        var normalizedParticipantEmail = NormalizeEmail(participantEmail);
        var sanitizedEvents = new List<(long SeqId, PersonalDataExportAuditEventData Event)>();

        foreach (var streamEvents in auditEvents.GroupBy(auditEvent => auditEvent.StreamId, StringComparer.Ordinal))
        {
            var currentOwnerEmail = normalizedParticipantEmail;

            foreach (var auditEvent in streamEvents.OrderByDescending(auditEvent => auditEvent.SeqId))
            {
                if (auditEvent.RedactedAt is not null)
                {
                    // Retention redaction removes the ownership data. Only keep the row when the
                    // already-known owner for this point in the replay is the verified recipient;
                    // never infer ownership from the redacted payload itself.
                    if (IsOwner(currentOwnerEmail, normalizedParticipantEmail))
                        sanitizedEvents.Add((auditEvent.SeqId, Sanitize(auditEvent, participantEmail)));

                    // Whether or not this transition was attributable, its hidden identity fields
                    // cannot tell us who owned the RefTest before it, so earlier events must fail
                    // closed rather than inherit an assumed owner.
                    if (auditEvent.Type == RefTestDetailsUpdatedEventType)
                        currentOwnerEmail = null;

                    continue;
                }

                if (auditEvent.Type == RefTestDetailsUpdatedEventType)
                {
                    if (!TryReadUpdatedOwnerEmails(
                            auditEvent.Data,
                            out var oldOwnerEmail,
                            out var newOwnerEmail))
                    {
                        if (TryReadUnchangedOwnerUpdate(auditEvent.Data))
                        {
                            if (IsOwner(currentOwnerEmail, normalizedParticipantEmail))
                                sanitizedEvents.Add((
                                    auditEvent.SeqId,
                                    Sanitize(auditEvent, participantEmail)));

                            continue;
                        }

                        currentOwnerEmail = null;
                        continue;
                    }

                    var isSameAddressUpdate = oldOwnerEmail is not null
                                              && string.Equals(
                                                  oldOwnerEmail,
                                                  newOwnerEmail,
                                                  StringComparison.Ordinal);
                    if (IsOwner(currentOwnerEmail, normalizedParticipantEmail))
                    {
                        var data = isSameAddressUpdate
                            ? auditEvent.Data
                            : RedactOldIdentityValues(auditEvent.Data);
                        sanitizedEvents.Add((
                            auditEvent.SeqId,
                            Sanitize(auditEvent, participantEmail, data)));
                    }

                    currentOwnerEmail = oldOwnerEmail;
                    continue;
                }

                if (auditEvent.Type == RefTestCreatedEventType)
                {
                    currentOwnerEmail = TryReadCreatedOwnerEmail(auditEvent.Data);
                    if (IsOwner(currentOwnerEmail, normalizedParticipantEmail))
                        sanitizedEvents.Add((auditEvent.SeqId, Sanitize(auditEvent, participantEmail)));

                    continue;
                }

                if (IsOwner(currentOwnerEmail, normalizedParticipantEmail))
                    sanitizedEvents.Add((auditEvent.SeqId, Sanitize(auditEvent, participantEmail)));
            }
        }

        return sanitizedEvents
            .OrderBy(entry => entry.SeqId)
            .Select(entry => entry.Event)
            .ToList();
    }

    private static PersonalDataExportAuditEventData Sanitize(
        AuditEvent auditEvent,
        string participantEmail,
        string? data)
    {
        var (actorKind, actorName, actorEmail) = SanitizeActor(
            auditEvent.ActorName,
            auditEvent.ActorEmail,
            participantEmail);
        if (auditEvent.Type is Accepted or Acknowledged && auditEvent.ActorName == "Participant" &&
            string.IsNullOrEmpty(auditEvent.ActorEmail))
            actorKind = PersonalDataExportActorKind.Participant;

        return new PersonalDataExportAuditEventData(
            auditEvent.StreamId,
            auditEvent.Version,
            auditEvent.Type,
            auditEvent.Timestamp,
            actorKind,
            actorName,
            actorEmail,
            SanitizeData(data, participantEmail),
            auditEvent.IsArchived,
            auditEvent.RedactedAt);
    }

    private static string? TryReadCreatedOwnerEmail(string? data)
    {
        var eventData = ParseObjectData(data);
        if (eventData is null
            || !TryGetStringProperty(eventData, "email", out var email)
            || !TryNormalizeEmail(email, out var normalizedEmail))
            return null;

        return normalizedEmail;
    }

    private static bool TryReadUpdatedOwnerEmails(
        string? data,
        out string? oldOwnerEmail,
        out string newOwnerEmail)
    {
        oldOwnerEmail = null;
        newOwnerEmail = string.Empty;

        var eventData = ParseObjectData(data);
        var emailChange = eventData is null ? null : GetObjectProperty(eventData, "email");
        if (emailChange is null)
            return false;

        if ((TryGetStringProperty(emailChange, "old", out var oldEmail)
             || TryGetStringProperty(emailChange, "oldValue", out oldEmail))
            && TryNormalizeEmail(oldEmail, out var normalizedOldEmail))
            oldOwnerEmail = normalizedOldEmail;

        if ((!TryGetStringProperty(emailChange, "new", out var newEmail)
             && !TryGetStringProperty(emailChange, "newValue", out newEmail))
            || !TryNormalizeEmail(newEmail, out newOwnerEmail))
            return false;

        return true;
    }

    private static bool TryReadUnchangedOwnerUpdate(string? data)
    {
        var eventData = ParseObjectData(data);
        if (eventData is null || eventData.Count == 0)
            return false;

        var seenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in eventData)
        {
            if (!seenFields.Add(property.Key)
                || !NameChangeFields.Contains(property.Key)
                || property.Value is not JsonObject nameChange
                || !HasValidIdentityChangeShape(nameChange))
                return false;
        }

        return true;
    }

    private static bool HasValidIdentityChangeShape(JsonObject identityChange)
    {
        if (identityChange.Count != 2)
            return false;

        var seenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (identityChange.Any(property => !seenFields.Add(property.Key)))
            return false;

        // Older payloads may use oldValue/newValue, as accepted for email transitions above.
        return (TryGetStringProperty(identityChange, "old", out _)
                || TryGetStringProperty(identityChange, "oldValue", out _))
               && (TryGetStringProperty(identityChange, "new", out _)
                   || TryGetStringProperty(identityChange, "newValue", out _));
    }

    private static JsonObject? ParseObjectData(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
            return null;

        try
        {
            return JsonNode.Parse(data) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject? GetObjectProperty(JsonObject obj, string propertyName)
    {
        foreach (var property in obj)
        {
            if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                return property.Value as JsonObject;
        }

        return null;
    }

    private static bool TryGetStringProperty(JsonObject obj, string propertyName, out string value)
    {
        foreach (var property in obj)
        {
            if (!string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (property.Value is JsonValue jsonValue
                && jsonValue.TryGetValue<string>(out var text)
                && text is not null)
            {
                value = text;
                return true;
            }

            break;
        }

        value = string.Empty;
        return false;
    }

    private static string? RedactOldIdentityValues(string? data)
    {
        var eventData = ParseObjectData(data);
        if (eventData is null)
            return null;

        foreach (var property in eventData.ToArray())
        {
            if (!IdentityChangeFields.Contains(property.Key)
                || property.Value is not JsonObject identityChange)
                continue;

            foreach (var identityValue in identityChange.ToArray())
            {
                if (OldIdentityValueFields.Contains(identityValue.Key))
                    identityChange[identityValue.Key] = AuditPiiRedactor.RedactedValue;
            }
        }

        return eventData.ToJsonString();
    }

    private static bool TryNormalizeEmail(string? email, out string normalizedEmail)
    {
        var trimmedEmail = email?.Trim();
        if (string.IsNullOrEmpty(trimmedEmail) || !EmailAddressValidator.IsValid(trimmedEmail))
        {
            normalizedEmail = string.Empty;
            return false;
        }

        normalizedEmail = NormalizeEmail(trimmedEmail);
        return true;
    }

    private static (PersonalDataExportActorKind kind, string name, string email) SanitizeActor(
        string actorName,
        string actorEmail,
        string participantEmail)
    {
        if (string.Equals(actorEmail, AuditPiiRedactor.RedactedValue, StringComparison.Ordinal)
            || string.Equals(actorName, AuditPiiRedactor.RedactedValue, StringComparison.Ordinal))
        {
            return (
                PersonalDataExportActorKind.Redacted,
                string.Equals(actorName, AuditPiiRedactor.RedactedValue, StringComparison.Ordinal)
                    ? AuditPiiRedactor.RedactedValue
                    : string.Empty,
                string.Equals(actorEmail, AuditPiiRedactor.RedactedValue, StringComparison.Ordinal)
                    ? AuditPiiRedactor.RedactedValue
                    : string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(actorEmail)
            && string.Equals(NormalizeEmail(actorEmail), NormalizeEmail(participantEmail),
                StringComparison.Ordinal))
        {
            return (PersonalDataExportActorKind.Participant, actorName, actorEmail);
        }

        if (string.IsNullOrEmpty(actorEmail)
            && string.Equals(actorName, "Verified participant", StringComparison.Ordinal))
        {
            return (PersonalDataExportActorKind.VerifiedParticipant, string.Empty, string.Empty);
        }

        if (string.IsNullOrEmpty(actorEmail)
            && string.Equals(actorName, "System", StringComparison.Ordinal))
        {
            return (PersonalDataExportActorKind.System, string.Empty, string.Empty);
        }

        return (PersonalDataExportActorKind.Staff, string.Empty, string.Empty);
    }

    private static string? SanitizeData(string? data, string participantEmail)
    {
        if (string.IsNullOrWhiteSpace(data))
            return data;

        try
        {
            var node = JsonNode.Parse(data);
            if (node is not JsonObject and not JsonArray)
                return null;

            SanitizeNode(node, participantEmail);
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            // Audit payloads normally contain JSON objects. If a legacy/malformed value cannot be
            // inspected safely, omit its details rather than copying arbitrary text to an export.
            return null;
        }
    }

    private static void SanitizeNode(JsonNode? node, string participantEmail)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(property => property.Key).ToArray())
                {
                    if (ThirdPartyFields.Contains(key) || SensitiveFields.Contains(key))
                    {
                        obj.Remove(key);
                        continue;
                    }

                    if (obj[key] is JsonValue value
                        && value.TryGetValue<string>(out var text)
                        && text is not null)
                    {
                        var safeText = RemoveOtherEmails(text, participantEmail);
                        if (!string.Equals(safeText, text, StringComparison.Ordinal))
                            obj[key] = safeText;
                    }
                    else
                    {
                        SanitizeNode(obj[key], participantEmail);
                    }
                }

                break;

            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is JsonValue value
                        && value.TryGetValue<string>(out var text)
                        && text is not null)
                    {
                        var safeText = RemoveOtherEmails(text, participantEmail);
                        if (!string.Equals(safeText, text, StringComparison.Ordinal))
                            array[index] = safeText;
                    }
                    else
                    {
                        SanitizeNode(array[index], participantEmail);
                    }
                }

                break;
        }
    }

    private static string RemoveOtherEmails(string value, string participantEmail)
    {
        var normalizedParticipantEmail = NormalizeEmail(participantEmail);
        return EmailAddressPattern.Replace(value, match =>
            string.Equals(
                NormalizeEmail(match.Value),
                normalizedParticipantEmail,
                StringComparison.Ordinal)
                ? match.Value
                : AuditPiiRedactor.RedactedValue);
    }

    private static bool IsOwner(string? ownerEmail, string participantEmail) =>
        ownerEmail is not null
        && string.Equals(ownerEmail, participantEmail, StringComparison.Ordinal);

    private static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();
}
