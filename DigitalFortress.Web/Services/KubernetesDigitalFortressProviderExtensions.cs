using k8s;

namespace DigitalFortress.Web.Services;

public static class KubernetesDigitalFortressProviderExtensions
{
    // @spec SITE-005 SITE-026
    public static DigitalFortressProviderBuilder AddKubernetes(this DigitalFortressProviderBuilder digitalFortress)
    {
        return digitalFortress.AddProvider(services =>
        {
            if (!HasKubernetesConfiguration())
            {
                return null;
            }

            var configuration = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildDefaultConfig();
            var client = new Kubernetes(configuration);
            return new KubernetesDigitalFortressProvider(client,
                logger: services.GetRequiredService<ILogger<KubernetesDigitalFortressProvider>>(),
                siteStatusProvider: services.GetService<ISiteStatusProvider<KubernetesDigitalFortressSiteResource>>() ??
                    new KubernetesSiteStatusProvider(client,
                        services.GetRequiredService<ILogger<KubernetesSiteStatusProvider>>()));
        });
    }

    private static bool HasKubernetesConfiguration() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBECONFIG")) ||
        File.Exists(KubernetesClientConfiguration.KubeConfigDefaultLocation);
}
