using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Editable form state for a personal site; categories are comma-separated.
/// </summary>
public sealed partial class PersonalSiteDraft
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    public string Categories { get; set; } = string.Empty;

    private IReadOnlyList<string>? loadedCategories;
    private string? loadedCategoriesText;

    internal static PersonalSiteDraft From(JsonElement site)
    {
        var categories = CategoriesOf(site);
        var text = string.Join(", ", categories);
        return new()
        {
            Name = Text(site, "name"),
            Url = Text(site, "url"),
            Description = Text(site, "description"),
            Icon = Text(site, "icon"),
            Categories = text,
            loadedCategories = categories,
            loadedCategoriesText = text
        };
    }

    internal static IReadOnlyList<string> CategoriesOf(JsonElement site) =>
        site.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array
            ? [.. categories.EnumerateArray().Where(category => category.ValueKind == JsonValueKind.String).Select(category => category.GetString()!)]
            : [];

    // Unedited categories keep their stored labels, which may contain commas.
    public IReadOnlyList<string> CategoryList => loadedCategories is { } loaded && Categories == loadedCategoriesText
        ? loaded
        : [.. Categories.Split(',')
            .Select(category => category.Trim())
            .Where(category => category.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    // @spec UX-025
    public IReadOnlyDictionary<string, string> Validate()
    {
        var errors = new Dictionary<string, string>();
        var name = Name.Trim();
        if (name.Length == 0)
            errors[nameof(Name)] = "Enter a name.";
        else if (name.EnumerateRunes().Count() > 120)
            errors[nameof(Name)] = "Use at most 120 characters.";

        var url = Url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            errors[nameof(Url)] = "Enter an absolute http:// or https:// URL.";
        else if (!string.IsNullOrEmpty(uri.UserInfo))
            errors[nameof(Url)] = "Remove the user name or password from the URL.";
        else if (Encoding.UTF8.GetByteCount(url) > 2048)
            errors[nameof(Url)] = "Use a URL of at most 2048 bytes.";

        if (Encoding.UTF8.GetByteCount(Description.Trim()) > 2000)
            errors[nameof(Description)] = "Use at most 2000 bytes.";

        var icon = Icon.Trim();
        if (icon.Length > 0 && (icon.Length > 64 || !IconPattern().IsMatch(icon)))
            errors[nameof(Icon)] = "Use a Bootstrap icon class such as \"bi bi-star\".";

        var categories = CategoryList;
        if (categories.Count > 20)
            errors[nameof(Categories)] = "Use at most 20 categories.";
        else if (categories.Any(category => Encoding.UTF8.GetByteCount(category) > 64))
            errors[nameof(Categories)] = "Use at most 64 bytes per category.";
        return errors;
    }

    internal JsonElement ToCreate()
    {
        var site = new JsonObject { ["name"] = Name.Trim(), ["url"] = Url.Trim() };
        if (Description.Trim() is { Length: > 0 } description) site["description"] = description;
        if (Icon.Trim() is { Length: > 0 } icon) site["icon"] = icon;
        if (CategoryList is { Count: > 0 } categories) site["categories"] = new JsonArray([.. categories.Select(c => JsonValue.Create(c))]);
        return JsonSerializer.SerializeToElement(site, WebJsonContext.Default.JsonObject);
    }

    internal JsonElement ToPatch(string id)
    {
        var site = new JsonObject
        {
            ["name"] = Name.Trim(),
            ["url"] = Url.Trim(),
            ["description"] = Description.Trim() is { Length: > 0 } description ? description : null,
            ["icon"] = Icon.Trim() is { Length: > 0 } icon ? icon : null,
            ["categories"] = CategoryList is { Count: > 0 } categories
                ? new JsonArray([.. categories.Select(c => JsonValue.Create(c))])
                : null
        };
        return JsonSerializer.SerializeToElement(new JsonObject { ["sites"] = new JsonObject { [id] = site } }, WebJsonContext.Default.JsonObject);
    }

    private static string Text(JsonElement site, string name) =>
        site.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    [GeneratedRegex(@"\Abi bi-[a-z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex IconPattern();
}
