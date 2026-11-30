using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Evaluates a site's linked workload from the synchronized workload state attached by the catalog watcher.
/// </summary>
public sealed partial class KubernetesSiteStatusProvider(ILogger? logger = null)
    : ISiteStatusProvider<KubernetesDigitalFortressSiteResource>
{
    private readonly ILogger _logger =
        logger ?? NullLogger<KubernetesSiteStatusProvider>.Instance;

    // @spec SITE-021 SITE-022 SITE-023 SITE-024 SITE-026
    public ValueTask<SiteStatus> GetSiteStatusAsync(
        KubernetesDigitalFortressSiteResource site, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var spec = site.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.");
        if (spec.WorkloadRef is not { } reference)
        {
            return ValueTask.FromResult(SiteStatus.Available);
        }

        var key = GetWorkloadKey(site);
        if (site.Workload is not { } observation)
        {
            throw new InvalidOperationException(
                $"DigitalFortressSite '{spec.Id}' workload {key} has not been synchronized.");
        }

        if (observation.Resource is not { } workload)
        {
            _logger.LogWarning(
                "DigitalFortressSite '{SiteId}' references missing {WorkloadKind} '{Namespace}/{WorkloadName}'.",
                spec.Id, reference.Kind, key.Namespace, reference.Name);
            return ValueTask.FromResult(SiteStatus.Unavailable);
        }

        if (workload.ValueKind != JsonValueKind.Object ||
            !workload.TryGetProperty("spec", out var workloadSpec) || workloadSpec.ValueKind != JsonValueKind.Object)
        {
            throw InvalidWorkload(spec.Id, reference);
        }

        int? replicas = null;
        if (workloadSpec.TryGetProperty("replicas", out var replicaValue) && replicaValue.ValueKind != JsonValueKind.Null)
        {
            if (replicaValue.ValueKind != JsonValueKind.Number || !replicaValue.TryGetInt32(out var count) || count < 0)
            {
                throw InvalidWorkload(spec.Id, reference);
            }
            replicas = count;
        }

        return ValueTask.FromResult((replicas ?? 1) > 0 ? SiteStatus.Available : SiteStatus.Unavailable);
    }

    /// <summary>
    /// Validates a site's workload reference and returns the named dependency to synchronize.
    /// </summary>
    // @spec SITE-024 SITE-032
    public static KubernetesResourceKey GetWorkloadKey(KubernetesDigitalFortressSiteResource site)
    {
        var spec = site.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.");
        var reference = spec.WorkloadRef ?? throw new InvalidOperationException("DigitalFortressSite has no workloadRef.");
        var kind = reference.Kind switch
        {
            "Deployment" => KubernetesResourceKind.Deployment,
            "StatefulSet" => KubernetesResourceKind.StatefulSet,
            "ReplicaSet" => KubernetesResourceKind.ReplicaSet,
            _ => (KubernetesResourceKind?)null
        };
        if (kind is null || string.IsNullOrEmpty(reference.Name) || reference.Name.Length > 253 ||
            !WorkloadNamePattern().IsMatch(reference.Name) || reference.AdditionalProperties?.Count > 0)
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' has an invalid workloadRef.");
        }

        var resourceNamespace = site.Metadata?.NamespaceProperty;
        if (string.IsNullOrWhiteSpace(resourceNamespace))
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' is missing its namespace for workloadRef.");
        }

        return new KubernetesResourceKey(kind.Value, resourceNamespace, reference.Name);
    }

    private static InvalidDataException InvalidWorkload(string siteId, KubernetesDigitalFortressWorkloadRef reference) =>
        new($"DigitalFortressSite '{siteId}' references {reference.Kind} '{reference.Name}' with invalid spec or replicas.");

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WorkloadNamePattern();
}
