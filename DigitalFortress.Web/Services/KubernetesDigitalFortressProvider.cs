using k8s;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DigitalFortress.Web.Services;

public sealed partial class KubernetesDigitalFortressProvider : IDigitalFortressProvider
{
    private const string Group = "digitalfortress.swick.app";
    private const string Version = "v1alpha1";
    private const string Plural = "digitalfortresssites";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IKubernetes _kubernetes;
    private readonly string _group;
    private readonly string _version;
    private readonly string _plural;
    private readonly ILogger<KubernetesDigitalFortressProvider> _logger;
    private readonly ISiteStatusProvider<KubernetesDigitalFortressSiteResource> _siteStatusProvider;

    public KubernetesDigitalFortressProvider(
        IKubernetes? kubernetes = null,
        string? group = null, string? version = null, string? plural = null,
        ILogger<KubernetesDigitalFortressProvider>? logger = null,
        ISiteStatusProvider<KubernetesDigitalFortressSiteResource>? siteStatusProvider = null)
    {
        _kubernetes = kubernetes ?? new Kubernetes(KubernetesClientConfiguration.BuildDefaultConfig());
        _group = group ?? Group;
        _version = version ?? Version;
        _plural = plural ?? Plural;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesDigitalFortressProvider>.Instance;
        _siteStatusProvider = siteStatusProvider ?? new KubernetesSiteStatusProvider(_kubernetes);
    }

    // @spec SITE-005 SITE-020 SITE-023 SITE-025 SITE-026 SITE-030
    public async ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default)
    {
        var response = await _kubernetes.CustomObjects.ListClusterCustomObjectAsync<JsonElement>(
            group: _group,
            version: _version,
            plural: _plural,
            cancellationToken: cancellationToken);

        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Kubernetes returned an invalid DigitalFortressSite list.");
        }

        var sites = new List<SiteInfo>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            var resource = item.Deserialize<KubernetesDigitalFortressSiteResource>(JsonOptions)
                ?? throw new InvalidDataException("Kubernetes returned an invalid DigitalFortressSite.");
            var spec = ValidateSiteSpec(resource);

            if (!ids.Add(spec.Id))
            {
                throw new InvalidDataException($"Duplicate DigitalFortressSite id '{spec.Id}'.");
            }

            var status = await _siteStatusProvider.GetSiteStatusAsync(resource, cancellationToken);
            sites.Add((await MapDigitalFortressSiteToSiteInfoAsync(resource, cancellationToken)) with
            {
                IsAvailable = status == SiteStatus.Available
            });
        }

        return new DigitalFortressDetails("Digital Fortress") { Sites = sites };
    }

    // @spec SITE-005 SITE-020 SITE-023 SITE-025 SITE-026 SITE-030
    public async ValueTask<SiteInfo?> GetSiteAsync(string siteId, CancellationToken cancellationToken = default)
    {
        var response = await _kubernetes.CustomObjects.ListClusterCustomObjectAsync<JsonElement>(
            group: _group,
            version: _version,
            plural: _plural,
            cancellationToken: cancellationToken);

        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Kubernetes returned an invalid DigitalFortressSite list.");
        }

        var matchingResources = items.EnumerateArray()
            .Select(item => item.Deserialize<KubernetesDigitalFortressSiteResource>(JsonOptions)
                ?? throw new InvalidDataException("Kubernetes returned an invalid DigitalFortressSite."))
            .Where(resource => string.Equals(
                (resource.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.")).Id,
                siteId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matchingResources.Length == 0)
        {
            return null;
        }
        if (matchingResources.Length > 1)
        {
            throw new InvalidDataException($"Duplicate DigitalFortressSite id '{siteId}'.");
        }

        var resource = matchingResources[0];
        ValidateSiteSpec(resource);
        var status = await _siteStatusProvider.GetSiteStatusAsync(resource, cancellationToken);
        return (await MapDigitalFortressSiteToSiteInfoAsync(resource, cancellationToken)) with
        {
            IsAvailable = status == SiteStatus.Available
        };
    }

    // @spec SITE-007
    private async ValueTask<SiteInfo> MapDigitalFortressSiteToSiteInfoAsync(
        KubernetesDigitalFortressSiteResource resource, CancellationToken cancellationToken)
    {
        var spec = ValidateSiteSpec(resource);
        var site = MapDigitalFortressSiteToSiteInfo(spec, _logger);
        if (spec.ContentRef is { } contentRef)
        {
            if (string.IsNullOrWhiteSpace(contentRef.Name))
            {
                throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' has an invalid contentRef.");
            }

            var resourceNamespace = resource.Metadata?.NamespaceProperty;
            if (string.IsNullOrWhiteSpace(resourceNamespace))
            {
                throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' is missing its namespace for contentRef.");
            }

            var configMap = await _kubernetes.CoreV1.ReadNamespacedConfigMapAsync(
                contentRef.Name, resourceNamespace, cancellationToken: cancellationToken);
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var entry in configMap.Data ?? new Dictionary<string, string>())
            {
                files.Add(entry.Key, Encoding.UTF8.GetBytes(entry.Value));
            }
            foreach (var entry in configMap.BinaryData ?? new Dictionary<string, byte[]>())
            {
                files.Add(entry.Key, entry.Value);
            }

            if (contentRef.Key is { } key)
            {
                if (!files.TryGetValue(key, out var value))
                {
                    throw new InvalidDataException($"ConfigMap '{contentRef.Name}' does not contain key '{key}'.");
                }
                files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [key] = value };
            }

            site = site with { Content = new ConfigMapFileProvider(files) };
        }

        return site;
    }

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SiteIdPattern();

    private static KubernetesDigitalFortressSiteSpec ValidateSiteSpec(KubernetesDigitalFortressSiteResource resource)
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
        KubernetesDigitalFortressSiteSpec spec, ILogger<KubernetesDigitalFortressProvider>? logger = null)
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

    private static AppStore MapStore(string? store, string siteId, string appName, ILogger<KubernetesDigitalFortressProvider>? logger)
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
        string? store, string siteId, string appName, ILogger<KubernetesDigitalFortressProvider>? logger)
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
}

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
