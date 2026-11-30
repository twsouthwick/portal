using System.Text.Json;
using System.Text.RegularExpressions;
using k8s;

namespace DigitalFortress.Web.Services;

public sealed partial class KubernetesSiteStatusProvider(IKubernetes kubernetes)
    : ISiteStatusProvider<KubernetesDigitalFortressSiteResource>
{
    // @spec SITE-021 SITE-022 SITE-023 SITE-024 SITE-026
    public async ValueTask<SiteStatus> GetSiteStatusAsync(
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
            return SiteStatus.Available;
        }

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

        var labelSelector = string.Join(",", labels.Select(label => $"{label.Key}={label.Value}"));
        string? continuation = null;
        do
        {
            var pods = await kubernetes.CoreV1.ListNamespacedPodAsync(
                resourceNamespace, labelSelector: labelSelector, continueParameter: continuation,
                cancellationToken: cancellationToken);
            if (pods?.Items is null)
            {
                throw new InvalidDataException($"Kubernetes returned an invalid pod list for DigitalFortressSite '{spec.Id}'.");
            }

            if (pods.Items.Any(pod =>
                pod.Metadata?.DeletionTimestamp is null &&
                pod.Status?.Phase == "Running" &&
                pod.Status.Conditions?.Any(condition => condition.Type == "Ready" && condition.Status == "True") == true))
            {
                return SiteStatus.Available;
            }

            continuation = pods.Metadata?.ContinueProperty;
        } while (!string.IsNullOrEmpty(continuation));

        return SiteStatus.Unavailable;
    }

    private static bool IsValidLabel(string key, string? value)
    {
        var parts = key.Split('/');
        if (parts.Length > 2 ||
            (parts.Length == 2 && (parts[0].Length is 0 or > 253 || !DnsSubdomainPattern().IsMatch(parts[0]))))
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
