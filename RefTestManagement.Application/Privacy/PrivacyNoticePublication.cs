using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Privacy;

namespace Handball.Belgium.RefTestManagement.Application.Privacy;

/// <summary>A complete reviewed package. Hosts validate archived copy without consulting local settings.</summary>
public sealed class PrivacyNoticePublication
{
    private const int Format = 1;
    private static readonly string[] Languages = ["en", "nl", "fr", "de"];
    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.FindSystemTimeZoneById(BrusselsTime.ZoneId);

    // Keep the serialized contract separate from digest, database identity and operational metadata.
    private sealed record Package(int Format, string NoticeVersion, DateOnly EffectiveDate,
        string ControllerName, string ControllerAddress, string ContactEmail, int RetentionYears,
        PrivacyNoticeDocument[] Translations);

    private readonly Package _package;
    public string NoticeVersion => _package.NoticeVersion;
    public DateOnly EffectiveDate => _package.EffectiveDate;
    public DateTime EffectiveAtUtc { get; }
    public string Digest { get; }
    public string Document { get; }
    public string ControllerName => _package.ControllerName;
    public string ControllerAddress => _package.ControllerAddress;
    public string ContactEmail => _package.ContactEmail;
    public int RetentionYears => _package.RetentionYears;
    public PrivacyNoticeDocument[] Translations => _package.Translations;

    private PrivacyNoticePublication(Package package, IReadOnlyDictionary<string, string> values)
    {
        _package = package;
        if (package.Format != Format || Translations?.Length != Languages.Length)
            throw new ArgumentException("Unsupported or incomplete privacy notice.");

        for (var i = 0; i < Languages.Length; i++)
        {
            if (Translations[i]?.Language != Languages[i]) throw new ArgumentException("Invalid notice language.");
            Translations[i].Validate(values);
        }

        EffectiveAtUtc = TimeZoneInfo.ConvertTimeToUtc(EffectiveDate.ToDateTime(TimeOnly.MinValue), Brussels);
        Document = JsonSerializer.Serialize(package);
        if (Document.Length > 512_000) throw new ArgumentException("Notice package is too large.");
        Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Document)));
    }

    /// <summary>Validate all four original catalogues and extract only the reviewed public fields.</summary>
    public static PrivacyNoticePublication Create(PrivacyConfiguration settings,
        IReadOnlyDictionary<string, string> locales, string identityProvider)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(locales);
        if (identityProvider is not ("Auth0" or "Keycloak"))
            throw new ArgumentException("Unsupported notice identity provider.", nameof(identityProvider));
        if (locales.Count != Languages.Length || locales.Keys.Any(key => !Languages.Contains(key)))
            throw new ArgumentException("Expected one catalogue for each supported notice language.");

        var package = new Package(Format, PrivacyNoticeEdition.NormalizeVersion(settings.NoticeVersion),
            settings.NoticeEffectiveDate, settings.ControllerName, settings.ControllerAddress, settings.ContactEmail,
            settings.RetentionYears, []);
        var values = PublicValues(package);
        // The rendered text is covered by the digest. Historical reads never consult the live provider.
        values.Add("identityProvider", identityProvider);
        try
        {
            var translations = Languages.Select(language =>
                PrivacyNoticeDocument.Render(language, locales[language], values)).ToArray();
            return new PrivacyNoticePublication(package with { Translations = translations }, values);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JSON diagnostics can contain fragments of a catalogue or configuration.
            throw new ArgumentException("Invalid notice translation catalogue.");
        }
    }

    /// <summary>Reject an unsupported, corrupt or misidentified edition, even on a historical read.</summary>
    public static PrivacyNoticePublication Read(PrivacyNoticeEdition edition)
    {
        ArgumentNullException.ThrowIfNull(edition);
        if (edition.Id == Guid.Empty || edition.Document is not { Length: > 0 and <= 512_000 })
            throw new ArgumentException("Invalid stored notice.");

        Package package;
        try
        {
            package = JsonSerializer.Deserialize<Package>(edition.Document)
                ?? throw new ArgumentException("Missing stored notice.");
        }
        catch (JsonException)
        {
            throw new ArgumentException("Invalid stored notice.");
        }

        var publication = new PrivacyNoticePublication(package, PublicValues(package));
        if (edition.NoticeVersion != publication.NoticeVersion || edition.EffectiveDate != publication.EffectiveDate ||
            edition.EffectiveAtUtc.Kind != DateTimeKind.Utc || edition.EffectiveAtUtc != publication.EffectiveAtUtc ||
            edition.Document != publication.Document || edition.Digest != publication.Digest)
            throw new ArgumentException("Stored notice failed its integrity check.");
        return publication;
    }

    private static Dictionary<string, string> PublicValues(Package package)
    {
        if (package.NoticeVersion != PrivacyNoticeEdition.NormalizeVersion(package.NoticeVersion) ||
            package.EffectiveDate == default || package.RetentionYears is < 1 or > 3)
            throw new ArgumentException("Invalid notice metadata.");

        PrivacyNoticeDocument.ValidateText(package.ControllerName, 256);
        PrivacyNoticeDocument.ValidateText(package.ControllerAddress, 512);
        PrivacyNoticeDocument.ValidateText(package.ContactEmail, 254);
        if (!MailAddress.TryCreate(package.ContactEmail, out var address) || address.Address != package.ContactEmail ||
            package.ContactEmail.IndexOfAny(['?', '#', '%', '&', '"', ' ']) >= 0)
            throw new ArgumentException("Expected one public contact mailbox.");

        // Use the same calendar day and numeric representation on every publication host.
        return new(StringComparer.Ordinal)
        {
            ["controllerName"] = package.ControllerName,
            ["controllerAddress"] = package.ControllerAddress,
            ["contactEmail"] = package.ContactEmail,
            ["noticeVersion"] = package.NoticeVersion,
            ["effectiveDate"] = package.EffectiveDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            ["retentionYears"] = package.RetentionYears.ToString(CultureInfo.InvariantCulture)
        };
    }
}
