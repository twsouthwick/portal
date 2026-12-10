using k8s;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DigitalFortress.Kubernetes;

public static class KubernetesDataProtectionExtensions
{
    // @spec RUNTIME-007 RUNTIME-008 RUNTIME-009
    public static IDataProtectionBuilder PersistKeysToKubernetesSecret(
        this IDataProtectionBuilder builder, string namespaceName, string secretName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(secretName);

        var services = builder.Services;
        services.AddSingleton<IKubernetesSecretStore>(_ =>
        {
            var configuration = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildDefaultConfig();
            return new KubernetesSecretStore(new k8s.Kubernetes(configuration), namespaceName, secretName);
        });
        services.AddSingleton<IXmlRepository>(provider => new KubernetesDataProtectionXmlRepository(
            provider.GetRequiredService<IKubernetesSecretStore>(),
            TimeSpan.FromSeconds(30),
            provider.GetRequiredService<ILogger<KubernetesDataProtectionXmlRepository>>()));
        services.AddSingleton<KubernetesDataProtectionOptionsSetup>();
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(
            provider => provider.GetRequiredService<KubernetesDataProtectionOptionsSetup>());
        return builder;
    }
}
