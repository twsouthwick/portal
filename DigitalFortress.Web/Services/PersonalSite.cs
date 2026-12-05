using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DigitalFortress.Web.Services;

/// <summary>
/// A browser-only personal site from the signed-in user's account profile; never part of the provider catalog.
/// </summary>
public sealed record PersonalSiteInfo : SiteInfo;

public static class SiteSource
{
    // @spec UX-032
    public static string SourceKey(this SiteInfo site) =>
        site is PersonalSiteInfo ? $"personal:{site.Id}" : $"managed:{site.Id}";
}

public sealed class PersonalSiteDraft
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;

    /// <summary>Comma-separated category names.</summary>
    public string Categories { get; set; } = string.Empty;

    public static PersonalSiteDraft FromSite(SiteInfo site) => new()
    {
        Name = site.Name,
        Url = site.Url,
        Description = site.Description,
        Icon = site.Icon == "bi bi-globe" ? string.Empty : site.Icon,
        Categories = string.Join(", ", site.Categories)
    };

    public string[] CategoryList() => Categories
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // @spec UX-025 UX-029
    public IReadOnlyDictionary<string, string> Validate()
    {
        var errors = new Dictionary<string, string>();
        var name = Name.Trim();
        if (name.Length == 0)
            errors[nameof(Name)] = "Name is required.";
        else if (name.EnumerateRunes().Count() > 120)
            errors[nameof(Name)] = "Name must be 120 characters or fewer.";

        var url = Url.Trim();
        if (Encoding.UTF8.GetByteCount(url) > 2048 ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            errors[nameof(Url)] = "Enter an absolute http or https URL without a user name or password (2048 bytes or fewer).";

        if (Encoding.UTF8.GetByteCount(Description.Trim()) > 2000)
            errors[nameof(Description)] = "Description must be 2000 bytes or fewer.";

        var icon = Icon.Trim();
        if (icon.Length > 0 && (Encoding.UTF8.GetByteCount(icon) > 64 ||
            !Regex.IsMatch(icon, @"\Abi bi-[a-z0-9-]+\z", RegexOptions.CultureInvariant)))
            errors[nameof(Icon)] = "Icon must be a Bootstrap Icons class such as \"bi bi-journal\".";

        var categories = CategoryList();
        if (categories.Length > 20)
            errors[nameof(Categories)] = "Use at most 20 categories.";
        else if (categories.Any(category => Encoding.UTF8.GetByteCount(category) > 64))
            errors[nameof(Categories)] = "Each category must be 64 bytes or fewer.";
        else if (categories.Distinct(StringComparer.OrdinalIgnoreCase).Count() != categories.Length)
            errors[nameof(Categories)] = "Categories must not repeat (ignoring case).";

        return errors;
    }

    internal JsonElement ToCreateRequest()
    {
        var site = new JsonObject { ["name"] = Name.Trim(), ["url"] = Url.Trim() };
        if (Description.Trim() is { Length: > 0 } description) site["description"] = description;
        if (Icon.Trim() is { Length: > 0 } icon) site["icon"] = icon;
        if (CategoryList() is { Length: > 0 } categories)
            site["categories"] = new JsonArray([.. categories.Select(category => JsonValue.Create(category))]);
        return JsonSerializer.SerializeToElement(site);
    }

    internal JsonElement ToMergePatch(string id)
    {
        var categories = CategoryList();
        var site = new JsonObject
        {
            ["name"] = Name.Trim(),
            ["url"] = Url.Trim(),
            ["description"] = Description.Trim() is { Length: > 0 } description ? description : null,
            ["icon"] = Icon.Trim() is { Length: > 0 } icon ? icon : null,
            ["categories"] = categories.Length > 0
                ? new JsonArray([.. categories.Select(category => JsonValue.Create(category))])
                : null
        };
        return JsonSerializer.SerializeToElement(new JsonObject { ["sites"] = new JsonObject { [id] = site } });
    }
}
