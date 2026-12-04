using System.Text.Json;
using System.Text.RegularExpressions;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

public sealed partial class KubernetesSiteStatusProvider
    : ISiteStatusProvider<KubernetesDigitalFortressSiteResource>
{
    // @spec SITE-021 SITE-022 SITE-023 SITE-024 SITE-026
    public ValueTask<SiteStatus> GetSiteStatusAsync(
        KubernetesDigitalFortressSiteResource site, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var spec = site.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.");
        if (spec.LegacyWorkloadRef.ValueKind != JsonValueKind.Undefined)
        {
            throw new InvalidDataException(
                $"DigitalFortressSite '{spec.Id}' uses removed workloadRef; migrate to podSelector.matchLabels.");
        }

        if (spec.PodSelector is not { } selector)
        {
            return ValueTask.FromResult(SiteStatus.Available);
        }

        GetPodKey(site);
        var pods = site.Pods ?? throw new InvalidOperationException(
            $"DigitalFortressSite '{spec.Id}' pods have not been synchronized.");
        return ValueTask.FromResult(pods.Resources.Any(IsReady) ? SiteStatus.Available : SiteStatus.Unavailable);
    }

    // @spec SITE-024 SITE-032
    public static KubernetesResourceKey GetPodKey(KubernetesDigitalFortressSiteResource site)
    {
        var spec = site.Spec ?? throw new InvalidDataException("DigitalFortressSite is missing its spec.");
        if (spec.LegacyWorkloadRef.ValueKind != JsonValueKind.Undefined)
        {
            throw new InvalidDataException(
                $"DigitalFortressSite '{spec.Id}' uses removed workloadRef; migrate to podSelector.matchLabels.");
        }
        var selector = spec.PodSelector ?? throw new InvalidOperationException("DigitalFortressSite has no podSelector.");
        if (selector.MatchLabels is not { Count: > 0 } labels ||
            selector.AdditionalProperties?.Count > 0 ||
            labels.Any(label => !IsValidLabel(label.Key, label.Value)))
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' has an invalid podSelector.matchLabels.");
        }

        var resourceNamespace = site.Metadata?.NamespaceProperty;
        if (string.IsNullOrWhiteSpace(resourceNamespace))
        {
            throw new InvalidDataException($"DigitalFortressSite '{spec.Id}' is missing its namespace for podSelector.");
        }

        var labelSelector = string.Join(",", labels.OrderBy(label => label.Key, StringComparer.Ordinal)
            .Select(label => $"{label.Key}={label.Value}"));
        return new KubernetesResourceKey(KubernetesResourceKind.Pod, resourceNamespace, labelSelector);
    }

    private static bool IsReady(JsonElement pod) =>
        pod.ValueKind == JsonValueKind.Object &&
        (!pod.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind == JsonValueKind.Object &&
            (!metadata.TryGetProperty("deletionTimestamp", out var deletion) || deletion.ValueKind == JsonValueKind.Null)) &&
        pod.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
        status.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String &&
        phase.GetString() == "Running" &&
        status.TryGetProperty("conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array &&
        conditions.EnumerateArray().Any(condition =>
            condition.ValueKind == JsonValueKind.Object &&
            condition.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.GetString() == "Ready" &&
            condition.TryGetProperty("status", out var ready) && ready.ValueKind == JsonValueKind.String &&
            ready.GetString() == "True");

    private static bool IsValidLabel(string key, string? value)
    {
        var parts = key.Split('/');
        if (parts.Length > 2 ||
            (parts.Length == 2 && (parts[0].Length is 0 or > 253 ||
                parts[0].Split('.').Any(part => part.Length > 63) ||
                !DnsSubdomainPattern().IsMatch(parts[0]))))
        {
            return false;
        }

        var name = parts[^1];
        return name.Length is > 0 and <= 63 && LabelPattern().IsMatch(name) &&
            value is { Length: <= 63 } && (value.Length == 0 || LabelPattern().IsMatch(value));
    }

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DnsSubdomainPattern();

    [GeneratedRegex("^[A-Za-z0-9]([-A-Za-z0-9_.]*[A-Za-z0-9])?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LabelPattern();
}
