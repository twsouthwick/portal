using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

/// <summary>
/// Serves the Kubernetes catalog from the snapshot published by <see cref="KubernetesCatalogWatcher"/>.
/// </summary>
public sealed partial class KubernetesDigitalFortressProvider(KubernetesCatalogSnapshotStore store) : IDigitalFortressProvider
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // @spec SITE-030 SITE-035 SITE-036
    public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(GetAvailableDetails());
    }

    // @spec SITE-030 SITE-035 SITE-036
    public ValueTask<SiteInfo?> GetSiteAsync(string siteId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(GetAvailableDetails().Sites
            .FirstOrDefault(site => string.Equals(site.Id, siteId, StringComparison.OrdinalIgnoreCase)));
    }

    // @spec SITE-034
    public IChangeToken GetChangeToken() => store.GetChangeToken();

    private DigitalFortressDetails GetAvailableDetails()
    {
        var state = store.Current;
        return state switch
        {
            { Status: KubernetesCatalogStatus.Available, Details: { } details } => details,
            { Status: KubernetesCatalogStatus.Synchronizing } => throw new DigitalFortressCatalogUnavailableException(
                "The Kubernetes Digital Fortress catalog has not synchronized yet."),
            _ => throw new DigitalFortressCatalogUnavailableException(
                "The Kubernetes Digital Fortress catalog is unavailable.", state.Error)
        };
    }

    /// <summary>
    /// Maps a validated, available site and its synchronized ConfigMap (when referenced) to an immutable site entry.
    /// </summary>
    // @spec SITE-007 SITE-030 SITE-032
    internal static SiteInfo BuildSiteInfo(
        KubernetesDigitalFortressSiteResource resource, JsonElement? configMap, ILogger? logger)
    {
        var spec = ValidateSiteSpec(resource);
        var site = MapDigitalFortressSiteToSiteInfo(spec, logger);
        if (spec.ContentRef is not { } contentRef)
        {
            return site;
        }

        GetContentKey(resource);
        if (configMap is not { ValueKind: JsonValueKind.Object } map)
        {
            throw new InvalidDataException(
                $"ConfigMap '{contentRef.Name}' referenced by DigitalFortressSite '{spec.Id}' was not found.");
        }

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (map.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in data.EnumerateObject())
            {
                files.Add(entry.Name, Encoding.UTF8.GetBytes(entry.Value.GetString() ?? string.Empty));
            }
        }
        if (map.TryGetProperty("binaryData", out var binaryData) && binaryData.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in binaryData.EnumerateObject())
            {
                files.Add(entry.Name, entry.Value.GetBytesFromBase64());
            }
        }

        if (contentRef.Key is { } key)
        {
            if (!files.TryGetValue(key, out var value))
            {
                throw new InvalidDataException($"ConfigMap '{contentRef.Name}' does not contain key '{key}'.");
            }
            files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [key] = value };
        }

        return site with { Content = new ConfigMapFileProvider(files) };
    }

    /// <summary>
    /// Validates a site's content reference and returns the named ConfigMap to synchronize.
    /// </summary>
    // @spec SITE-032
    internal static KubernetesResourceKey GetContentKey(KubernetesDigitalFortressSiteResource resource)
    {
        var spec = ValidateSiteSpec(resource);
        var contentRef = spec.ContentRef ?? throw new InvalidOperationException("DigitalFortressSite has no contentRef.");
        if (string.IsNullOrWhiteSpace(contentRef.Name))
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' has an invalid contentRef.");
        }

        var resourceNamespace = resource.Metadata?.NamespaceProperty;
        if (string.IsNullOrWhiteSpace(resourceNamespace))
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' is missing its namespace for contentRef.");
        }

        return new KubernetesResourceKey(KubernetesResourceKind.ConfigMap, resourceNamespace, contentRef.Name);
    }

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SiteIdPattern();

    internal static KubernetesDigitalFortressSiteSpec ValidateSiteSpec(KubernetesDigitalFortressSiteResource resource)
    {
        var spec = resource.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.");
        if (string.IsNullOrEmpty(spec.Id) || spec.Id.Length > 63 ||
            !SiteIdPattern().IsMatch(spec.Id) || string.IsNullOrWhiteSpace(spec.Name))
        {
            throw new InvalidDataException("DigitalFortressSite must have a valid id and a non-empty name.");
        }
        return spec;
    }

    public static SiteInfo MapDigitalFortressSiteToSiteInfo(
        KubernetesDigitalFortressSiteSpec spec, ILogger? logger = null)
    {
        return new SiteInfo
        {
            Id = spec.Id,
            Name = spec.Name,
            Description = spec.Description,
            Url = spec.Url,
            Apps = spec.Apps.Select(app => new SiteApp
            {
                Name = app.Name,
                Scheme = app.Scheme,
                Store = MapStore(app.Store, spec.Id, app.Name, logger),
                StoreId = app.StoreId
            }).ToArray(),
            Icon = spec.Icon,
            Categories = spec.Categories ?? [],
            UsageInstructions = spec.UsageInstructions ?? string.Empty,
            Roles = spec.Roles ?? [],
            IsPrivate = spec.IsPrivate,
            IsInternal = spec.IsInternal
        };
    }

    private static AppStore MapStore(string? store, string siteId, string appName, ILogger? logger)
    {
        return store?.ToLowerInvariant() switch
        {
            null or "" or "none" => AppStore.None,
            "apple" => AppStore.Apple,
            "macos" => AppStore.MacOS,
            "google" => AppStore.Google,
            "microsoft" => AppStore.Microsoft,
            "windows" => AppStore.Windows,
            "linux" => AppStore.Linux,
            _ => LogUnknownStore(store, siteId, appName, logger)
        };
    }

    private static AppStore LogUnknownStore(
        string? store, string siteId, string appName, ILogger? logger)
    {
        logger?.LogWarning(
            "Unknown app store '{Store}' for app '{AppName}' on DigitalFortressSite '{SiteId}'; using no store.",
            store, appName, siteId);
        return AppStore.None;
    }

    private sealed class ConfigMapFileProvider(IReadOnlyDictionary<string, byte[]> files) : IFileProvider
    {
        public IFileInfo GetFileInfo(string subpath) =>
            files.TryGetValue(subpath, out var bytes) ? new ConfigMapFileInfo(subpath, bytes) : new NotFoundFileInfo(subpath);

        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class ConfigMapFileInfo(string name, byte[] bytes) : IFileInfo
    {
        public bool Exists => true;
        public long Length => bytes.Length;
        public string? PhysicalPath => null;
        public string Name => name;
        public DateTimeOffset LastModified => DateTimeOffset.MinValue;
        public bool IsDirectory => false;
        public Stream CreateReadStream() => new MemoryStream(bytes, writable: false);
    }
}

public sealed class KubernetesDigitalFortressSiteResource
{
    public k8s.Models.V1ObjectMeta? Metadata { get; init; }
    public KubernetesDigitalFortressSiteSpec? Spec { get; init; }

    /// <summary>
    /// The synchronized matching pods, attached by the catalog watcher before status evaluation.
    /// </summary>
    [JsonIgnore]
    public KubernetesPodObservation? Pods { get; init; }
}

/// <summary>
/// The synchronized state of pods matching a site's selector.
/// </summary>
public sealed record KubernetesPodObservation(IReadOnlyCollection<JsonElement> Resources);

public sealed class KubernetesDigitalFortressSiteSpec
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Icon { get; init; } = "bi bi-globe";
    public IReadOnlyList<string>? Categories { get; init; }
    public string? UsageInstructions { get; init; }
    public IReadOnlyList<string>? Roles { get; init; }
    public bool IsPrivate { get; init; }
    public bool IsInternal { get; init; }
    public IReadOnlyList<KubernetesDigitalFortressAppSpec> Apps { get; init; } = [];
    public KubernetesDigitalFortressContentRef? ContentRef { get; init; }
    public KubernetesDigitalFortressPodSelector? PodSelector { get; init; }

    [JsonPropertyName("workloadRef")]
    public JsonElement LegacyWorkloadRef { get; init; }
}

public sealed class KubernetesDigitalFortressPodSelector
{
    public IReadOnlyDictionary<string, string>? MatchLabels { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

public sealed class KubernetesDigitalFortressAppSpec
{
    public string Name { get; init; } = string.Empty;
    public string Scheme { get; init; } = string.Empty;
    public string? Store { get; init; }
    public string StoreId { get; init; } = string.Empty;
}

public sealed class KubernetesDigitalFortressContentRef
{
    public string Name { get; init; } = string.Empty;
    public string? Key { get; init; }
}
