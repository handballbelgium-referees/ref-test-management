using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.EntityFrameworkCore;
using Path = System.IO.Path;

namespace Handball.Belgium.RefTestManagement.Api.Services;

/// <summary>Offline publication only. The command has no network listener and cannot apply migrations.</summary>
internal static class PrivacyNoticePublicationCommand
{
    private const string Check = "--check-privacy-notice";
    private const string Publish = "--publish-privacy-notice";

    internal static bool IsRequested(string[] args) =>
        args.Any(arg => arg.StartsWith(Check, StringComparison.OrdinalIgnoreCase) ||
                        arg.StartsWith(Publish, StringComparison.OrdinalIgnoreCase));

    /// <summary>Bind the same reviewed public inputs for both preview and publication.</summary>
    internal static PrivacyNoticePublication CreateCandidate(IConfiguration configuration,
        IReadOnlyDictionary<string, string> locales)
    {
        var section = configuration.GetSection(nameof(PrivacyConfiguration));
        string[] required = ["ControllerName", "ControllerAddress", "ContactEmail",
            "NoticeVersion", "NoticeEffectiveDate", "RetentionYears"];
        if (required.Any(key => string.IsNullOrWhiteSpace(section[key])))
            throw new InvalidOperationException();

        // Use the same public display name as the sign-in information query.
        var provider = IdentityProviderSelector.SchemeName(IdentityProviderSelector.Resolve(configuration));
        return PrivacyNoticePublication.Create(section.Get<PrivacyConfiguration>()!, locales, provider);
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [Check] and not [Publish, "--expected-digest", _])
        {
            Console.Error.WriteLine("Use --check-privacy-notice or --publish-privacy-notice --expected-digest DIGEST.");
            return 2;
        }

        try
        {
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            var configuration = builder.Configuration;
            if (string.IsNullOrWhiteSpace(configuration["DatabaseProvider"]) ||
                string.IsNullOrWhiteSpace(configuration.GetConnectionString("RefTestManagement")))
                throw new InvalidOperationException();

            var directory = Path.Combine(builder.Environment.ContentRootPath, "wwwroot", "i18n");
            var locales = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var language in new[] { "en", "nl", "fr", "de" })
            {
                var file = new FileInfo(Path.Combine(directory, language + ".json"));
                if (file.Length > 4_000_000) throw new InvalidOperationException();
                locales.Add(language, await File.ReadAllTextAsync(file.FullName, new System.Text.UTF8Encoding(false, true)));
            }

            var candidate = CreateCandidate(configuration, locales);
            builder.Services.AddRefTestManagementMigrationServices(configuration);
            await using var application = builder.Build();
            await using var scope = application.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RefTestManagementContext>();

            if (args[0] == Publish)
            {
                var edition = await PrivacyNoticeArchive.PublishAsync(db, candidate, args[2], CancellationToken.None);
                Console.WriteLine($"Publication confirmed {edition.Id:D} {edition.NoticeVersion} {edition.EffectiveDate:yyyy-MM-dd}");
                return 0;
            }

            // Preview the reviewed public text on an operator terminal only. Do not send it to automation logs.
            if (!Console.IsOutputRedirected)
            {
                foreach (var translation in candidate.Translations)
                {
                    Console.WriteLine($"{translation.Language} — {translation.Title} — {translation.Updated}");
                    Console.WriteLine($"{translation.Consent} {translation.LinkLabel}");
                    foreach (var part in translation.Sections)
                    {
                        Console.WriteLine(part.Title);
                        foreach (var paragraph in part.Paragraphs) Console.WriteLine(paragraph);
                        if (part.LinkLabel != null) Console.WriteLine(part.LinkLabel);
                    }
                }
            }

            var active = await PrivacyNoticeArchive.LoadAsync(db, null, CancellationToken.None);
            var stored = await db.PrivacyNoticeEditions.AsNoTracking()
                .SingleOrDefaultAsync(e => e.NoticeVersion == candidate.NoticeVersion);
            Console.WriteLine($"Candidate {candidate.NoticeVersion} {candidate.EffectiveDate:yyyy-MM-dd} {candidate.Digest}");
            Console.WriteLine($"Current {active?.Edition.Id.ToString("D") ?? "unavailable"}");
            if (stored != null && (stored.Digest != candidate.Digest || stored.Document != candidate.Document ||
                stored.EffectiveAtUtc != candidate.EffectiveAtUtc || stored.EffectiveDate != candidate.EffectiveDate))
                throw new InvalidOperationException();

            Console.WriteLine($"Matching publication {stored?.Id.ToString("D") ?? "absent"}");
            return 0;
        }
        catch (Exception)
        {
            // Files, the configuration binder and provider exceptions can all contain sensitive inputs.
            Console.Error.WriteLine("Notice verification failed. Check the reviewed edition, package and database before retrying.");
            return 1;
        }
    }
}
