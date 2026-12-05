using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DigitalFortress.Web.Services;

internal static class UserProfileValidation
{
    internal const int MaxProfileBytes = 256 * 1024;
    internal const int MaxMigrationStateBytes = 64 * 1024;
    internal const int SupportedSchemaVersion = 1;

    // @spec SITE-038 SITE-039 SITE-041
    internal static void ValidateProfile(JsonElement profile)
    {
        if (profile.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("schemaVersion", out var schemaVersion) ||
            schemaVersion.ValueKind != JsonValueKind.Number ||
            !schemaVersion.TryGetInt32(out var version) || version != SupportedSchemaVersion ||
            !profile.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Object)
            throw new UserProfileDataException("A profile must use the supported schema version and contain settings and sites objects.");
        if (JsonSerializer.SerializeToUtf8Bytes(profile, WebJsonContext.Default.JsonElement).Length > MaxProfileBytes)
            throw new UserProfileDataException($"A profile cannot exceed {MaxProfileBytes} UTF-8 bytes.");
        if (sites.EnumerateObject().Take(101).Count() > 100)
            throw new UserProfileDataException("A profile cannot contain more than 100 personal sites.");
        foreach (var site in sites.EnumerateObject()) ValidateSite(site.Name, site.Value);
        foreach (var setting in settings.EnumerateObject())
            if (setting.Name != "hideOfflineApps" || setting.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new UserProfileDataException($"Profile setting '{setting.Name}' is not supported.");
    }

    private static void ValidateSite(string id, JsonElement site)
    {
        if (!IsSiteId(id) ||
            site.ValueKind != JsonValueKind.Object ||
            !site.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) || CountRunes(name.GetString()!) > 120 ||
            !site.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
            Encoding.UTF8.GetByteCount(url.GetString()!) > 2048 ||
            !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            throw new UserProfileDataException($"Personal site '{id}' has an invalid ID, name, or URL.");
        if (site.TryGetProperty("description", out var description) &&
            (description.ValueKind != JsonValueKind.String || Encoding.UTF8.GetByteCount(description.GetString()!) > 2000))
            throw new UserProfileDataException($"Personal site '{id}' has an invalid description.");
        if (site.TryGetProperty("icon", out var icon) &&
            (icon.ValueKind != JsonValueKind.String || Encoding.UTF8.GetByteCount(icon.GetString()!) > 64 ||
             !Regex.IsMatch(icon.GetString()!, @"\Abi bi-[a-z0-9-]+\z", RegexOptions.CultureInvariant)))
            throw new UserProfileDataException($"Personal site '{id}' has an invalid icon.");
        if (site.TryGetProperty("categories", out var categories))
        {
            if (categories.ValueKind != JsonValueKind.Array || categories.GetArrayLength() > 20)
                throw new UserProfileDataException($"Personal site '{id}' has invalid categories.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var category in categories.EnumerateArray())
                if (category.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(category.GetString()) ||
                    Encoding.UTF8.GetByteCount(category.GetString()!) > 64 || !names.Add(category.GetString()!))
                    throw new UserProfileDataException($"Personal site '{id}' has invalid or duplicate categories.");
        }

        foreach (var property in site.EnumerateObject())
            if (property.Name is not ("name" or "url" or "description" or "icon" or "categories"))
                throw new UserProfileDataException($"Personal site '{id}' contains unsupported field '{property.Name}'.");
    }

    private static int CountRunes(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes()) count++;
        return count;
    }

    internal static bool IsSiteId(string id) =>
        Guid.TryParseExact(id, "D", out _) && id[14] is >= '1' and <= '8' &&
        id[19] is '8' or '9' or 'a' or 'A' or 'b' or 'B';
}
