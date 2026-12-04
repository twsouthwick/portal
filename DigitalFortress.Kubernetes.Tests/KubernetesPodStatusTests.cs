using System.Text.Json;
using DigitalFortress.Core;
using DigitalFortress.Kubernetes;
using Xunit;

namespace DigitalFortress.Kubernetes.Tests;

public sealed class KubernetesPodStatusTests
{
    // @spec SITE-022 SITE-023
    [Theory]
    [InlineData("""[]""", SiteStatus.Unavailable)]
    [InlineData("""[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"False"}]}}]""", SiteStatus.Unavailable)]
    [InlineData("""[{"status":{"phase":"Pending","conditions":[{"type":"Ready","status":"True"}]}}]""", SiteStatus.Unavailable)]
    [InlineData("""[{"metadata":{"deletionTimestamp":"2026-11-30T12:00:00Z"},"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]""", SiteStatus.Unavailable)]
    [InlineData("""[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]""", SiteStatus.Available)]
    public async Task EvaluatesSynchronizedPods(string json, SiteStatus expected)
    {
        using var document = JsonDocument.Parse(json);
        var site = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = "site-ns" },
            Spec = new()
            {
                Id = "home", Name = "Home",
                PodSelector = new() { MatchLabels = new Dictionary<string, string> { ["app"] = "home" } }
            },
            Pods = new(document.RootElement.EnumerateArray().Select(pod => pod.Clone()).ToArray())
        };

        Assert.Equal(expected, await new KubernetesSiteStatusProvider().GetSiteStatusAsync(site));
    }

    // @spec SITE-024 SITE-032
    [Fact]
    public void CanonicalizesSelectorKey()
    {
        var site = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = "site-ns" },
            Spec = new()
            {
                Id = "home", Name = "Home",
                PodSelector = new()
                {
                    MatchLabels = new Dictionary<string, string> { ["tier"] = "web", ["app"] = "home" }
                }
            }
        };

        Assert.Equal(new KubernetesResourceKey(KubernetesResourceKind.Pod, "site-ns", "app=home,tier=web"),
            KubernetesSiteStatusProvider.GetPodKey(site));
    }

    // @spec SITE-024
    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"matchLabels":{}}""")]
    [InlineData("""{"matchLabels":{"":"value"}}""")]
    [InlineData("""{"matchLabels":{"app":"bad,value"}}""")]
    [InlineData("""{"matchLabels":{"app":null}}""")]
    [InlineData("""{"matchLabels":{"UPPER.example/app":"home"}}""")]
    [InlineData("""{"matchLabels":{"a/b/c":"home"}}""")]
    [InlineData("""{"matchLabels":{"app":"home"},"namespace":"other"}""")]
    [InlineData("""{"matchLabels":{"app":"home"},"matchExpressions":[]}""")]
    public void RejectsInvalidSelectors(string selector)
    {
        var site = JsonSerializer.Deserialize<KubernetesDigitalFortressSiteResource>($$$"""
            {"metadata":{"namespace":"site-ns"},"spec":{"id":"home","name":"Home","podSelector":{{{selector}}}}}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Throws<InvalidDataException>(() => KubernetesSiteStatusProvider.GetPodKey(site));
    }

    // @spec SITE-024
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectsMissingNamespace(string? siteNamespace)
    {
        var site = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = siteNamespace },
            Spec = new()
            {
                Id = "home", Name = "Home",
                PodSelector = new() { MatchLabels = new Dictionary<string, string> { ["app"] = "home" } }
            }
        };

        Assert.Throws<InvalidDataException>(() => KubernetesSiteStatusProvider.GetPodKey(site));
    }

    // @spec SITE-024
    [Fact]
    public void RejectsOverlongDnsLabelInSelectorPrefix()
    {
        var site = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = "site-ns" },
            Spec = new()
            {
                Id = "home", Name = "Home",
                PodSelector = new()
                {
                    MatchLabels = new Dictionary<string, string> { [$"{new string('a', 64)}.example/app"] = "home" }
                }
            }
        };

        Assert.Throws<InvalidDataException>(() => KubernetesSiteStatusProvider.GetPodKey(site));
    }

    // @spec SITE-024
    [Fact]
    public async Task PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var site = new KubernetesDigitalFortressSiteResource { Spec = new() { Id = "home", Name = "Home" } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new KubernetesSiteStatusProvider().GetSiteStatusAsync(site, cancellation.Token));
    }
}
