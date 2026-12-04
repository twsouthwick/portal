using k8s;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

public static class KubernetesDigitalFortressProviderExtensions
{
    // @spec SITE-005 SITE-026 SITE-030 SITE-033
    public static DigitalFortressProviderBuilder AddKubernetes(this DigitalFortressProviderBuilder digitalFortress)
    {
        if (!HasKubernetesConfiguration())
        {
            return digitalFortress;
        }

        var services = digitalFortress.Host.Services;
        services.TryAddSingleton<KubernetesCatalogSnapshotStore>();
        services.TryAddSingleton<KubernetesCatalogWatcherOptions>();
        services.TryAddSingleton<IKubernetesResourceClient>(_ => new KubernetesResourceClient(() =>
        {
            var configuration = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildDefaultConfig();
            return new k8s.Kubernetes(configuration);
        }));
        services.TryAddSingleton(provider => new KubernetesCatalogWatcher(
            provider.GetRequiredService<KubernetesCatalogSnapshotStore>(),
            provider.GetRequiredService<IKubernetesResourceClient>(),
            provider.GetService<ISiteStatusProvider<KubernetesDigitalFortressSiteResource>>() ??
                new KubernetesSiteStatusProvider(),
            provider.GetRequiredService<ILogger<KubernetesCatalogWatcher>>(),
            provider.GetRequiredService<KubernetesCatalogWatcherOptions>()));
        services.AddHostedService(provider => provider.GetRequiredService<KubernetesCatalogWatcher>());

        return digitalFortress.AddProvider(provider =>
            new KubernetesDigitalFortressProvider(provider.GetRequiredService<KubernetesCatalogSnapshotStore>()));
    }

    private static bool HasKubernetesConfiguration() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBECONFIG")) ||
        File.Exists(KubernetesClientConfiguration.KubeConfigDefaultLocation);
}
