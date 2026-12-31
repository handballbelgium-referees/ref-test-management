using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Settings;

public enum SettingOperation { Set, Reset }

public sealed record ApplicationSettingChangeInput(SettingId Id, SettingOperation Operation,
    int? Number = null, bool? Flag = null, PublicationMode? Mode = null, string[]? Languages = null)
{
    private SettingsChange Change()
    {
        if (!Enum.IsDefined(Id) || !Enum.IsDefined(Operation))
            throw new SettingsValidationException("UNKNOWN");
        if (Operation == SettingOperation.Reset)
        {
            if (Number.HasValue || Flag.HasValue || Mode.HasValue || Languages != null)
                throw new SettingsValidationException("TYPE", Id);
            return new(Id, null);
        }

        if (Languages is { Length: > 4 } || Languages?.Any(s => s is not { Length: 2 }) == true)
            throw new SettingsValidationException("LANGUAGES", Id);
        return new(Id, new(Number, Flag, Mode, Languages == null ? null : [.. Languages]));
    }

    internal static (long Revision, SettingsChange[] Changes) Validate(string revision, ApplicationSettingChangeInput[] changes)
    {
        if (revision.Length is 0 or > 19 ||
            !long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value.ToString(CultureInfo.InvariantCulture) != revision)
            throw new SettingsValidationException("STALE");
        if (changes.Length == 0 || changes.Length > Enum.GetValues<SettingId>().Length)
            throw new SettingsValidationException("COUNT");
        return (value, [.. changes.Select(c => c.Change())]);
    }
}

public sealed record PreviewApplicationSettingsInput(string Revision, ApplicationSettingChangeInput[] Changes);
public sealed record ApplyApplicationSettingsInput(string Revision, ApplicationSettingChangeInput[] Changes, string Confirmation);
