using System.Text.Json;

namespace Handball.Belgium.RefTestManagement.Application.Privacy;

/// <summary>Plain text in one language. The client maps section keys to fixed destinations.</summary>
public sealed record PrivacyNoticeSection(string Key, string Title, string[] Paragraphs, string? LinkLabel)
{
    public override string ToString() => nameof(PrivacyNoticeSection);
}

/// <summary>All text offered for a single language, independent of later translation changes.</summary>
public sealed record PrivacyNoticeDocument(
    string Language, string Consent, string LinkLabel, string Title, string Updated, PrivacyNoticeSection[] Sections)
{
    // The order and link roles are part of format 1. Adding a section requires a new format
    // and a reader for both editions, so archived links keep their original meaning.
    private static readonly (string Key, string[] Paragraphs, string? Link)[] Layout =
    [
        ("controller", ["privacy.assistance.guidance", "privacy.controller.body"], "privacy.assistance.contact"),
        ("data", ["privacy.data.body"], null),
        ("participantGroups", ["privacy.participantGroups.purpose", "privacy.participantGroups.retention",
            "privacy.participantGroups.corrections"], null),
        ("purposes", ["privacy.purposes.body"], null),
        ("basis", ["privacy.basis.body"], null),
        ("recipients", ["privacy.recipients.body"], null),
        ("retention", ["privacy.retention.body"], null),
        ("rights", ["privacy.rights.body"], null),
        ("dataExport", ["privacy.dataExport.description"], "privacy.dataExport.requestLink"),
        ("consentWithdrawal", ["privacy.consentWithdrawal.description"], "privacy.consentWithdrawal.requestLink"),
        ("cookies", ["cookies.intro"], "footer.cookies")
    ];

    internal static PrivacyNoticeDocument Render(
        string language, string json, IReadOnlyDictionary<string, string> values)
    {
        using var locale = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });

        string Text(string key)
        {
            var item = locale.RootElement;
            foreach (var segment in key.Split('.'))
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(segment, out item))
                    throw new ArgumentException("Missing notice text.");

            if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("Invalid notice text.");
            var text = item.GetString()!;
            if (key == "privacy.recipients.body" &&
                (text.Contains("Auth0", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("Keycloak", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Use the configured provider in the recipient disclosure.");
            foreach (var name in RequiredValues(key, values))
            {
                var placeholder = "{{" + name + "}}";
                var index = text.IndexOf(placeholder, StringComparison.Ordinal);
                if (index < 0 || text.LastIndexOf(placeholder, StringComparison.Ordinal) != index)
                    throw new ArgumentException("Missing or repeated notice placeholder.");
                text = text.Replace(placeholder, values[name], StringComparison.Ordinal);
            }
            return text;
        }

        return new(language, Text("ref_test.privacy_consent"), Text("ref_test.privacy_consent_link"),
            Text("privacy.title"), Text("privacy.updated"),
            Layout.Select(section => new PrivacyNoticeSection(section.Key,
                Text(section.Key == "cookies" ? "cookies.title" : $"privacy.{section.Key}.title"),
                section.Paragraphs.Select(Text).ToArray(),
                section.Link is null ? null : Text(section.Link))).ToArray());
    }

    private static string[] RequiredValues(string key, IReadOnlyDictionary<string, string> values) => key switch
    {
        "privacy.updated" => ["effectiveDate", "noticeVersion"],
        "privacy.controller.body" => ["controllerName", "controllerAddress", "contactEmail"],
        // Only new editions have this rendering input. Format 1 also includes earlier, already rendered copy.
        "privacy.recipients.body" when values.ContainsKey("identityProvider") => ["identityProvider"],
        "privacy.retention.body" => ["retentionYears"],
        "privacy.rights.body" => ["contactEmail"],
        _ => []
    };

    internal void Validate(IReadOnlyDictionary<string, string> values)
    {
        void Check(string key, string text)
        {
            ValidateText(text);
            if (RequiredValues(key, values).Any(name => !text.Contains(values[name], StringComparison.Ordinal)))
                throw new ArgumentException("Incomplete public notice details.");
        }

        ValidateText(Consent);
        ValidateText(LinkLabel);
        ValidateText(Title);
        Check("privacy.updated", Updated);
        if (Sections?.Length != Layout.Length) throw new ArgumentException("Incomplete notice.");
        for (var i = 0; i < Layout.Length; i++)
        {
            var section = Sections[i];
            var expected = Layout[i];
            if (section is null || section.Key != expected.Key || section.Paragraphs?.Length != expected.Paragraphs.Length ||
                (section.LinkLabel is null) != (expected.Link is null))
                throw new ArgumentException("Invalid notice section.");
            ValidateText(section.Title);
            if (section.LinkLabel is not null) ValidateText(section.LinkLabel);
            for (var p = 0; p < expected.Paragraphs.Length; p++)
                Check(expected.Paragraphs[p], section.Paragraphs[p]);
        }
    }

    internal static void ValidateText(string text, int limit = 8192)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(char.IsControl) ||
            text.IndexOfAny(['<', '>', '{', '}', '\\']) >= 0 ||
            text.Contains("//", StringComparison.Ordinal) || text.Contains("](", StringComparison.Ordinal) ||
            text.Contains("www.", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("mailto:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("data:", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected bounded, plain notice text without links or placeholders.");
    }

    public override string ToString() => nameof(PrivacyNoticeDocument);
}
