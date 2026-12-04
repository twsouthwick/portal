using System.Net;
using System.Text;
using System.Xml.Linq;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

public interface IKubernetesSecretStore
{
    Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default);

    Task ReplaceAsync(V1Secret secret, CancellationToken cancellationToken = default);
}

public sealed class KubernetesSecretConflictException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// @spec RUNTIME-007 RUNTIME-008
public sealed class KubernetesSecretStore(
    IKubernetes kubernetes,
    string namespaceName,
    string secretName) : IKubernetesSecretStore
{
    public async Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await kubernetes.CoreV1.ReadNamespacedSecretAsync(
                secretName, namespaceName, cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"The configured Data Protection Secret '{namespaceName}/{secretName}' does not exist.",
                exception);
        }
    }

    public async Task ReplaceAsync(V1Secret secret, CancellationToken cancellationToken = default)
    {
        try
        {
            await kubernetes.CoreV1.ReplaceNamespacedSecretAsync(
                secret, secretName, namespaceName, cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            throw new KubernetesSecretConflictException(
                $"The Data Protection Secret '{namespaceName}/{secretName}' changed concurrently.",
                exception);
        }
    }
}

// @spec RUNTIME-007 RUNTIME-008
public sealed class KubernetesDataProtectionXmlRepository(IKubernetesSecretStore secretStore) : IXmlRepository
{
    private const int MaxWriteAttempts = 5;

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var secret = secretStore.ReadAsync().GetAwaiter().GetResult();
        return (secret.Data ?? new Dictionary<string, byte[]>())
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => XElement.Parse(Encoding.UTF8.GetString(item.Value)))
            .ToArray();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentException.ThrowIfNullOrWhiteSpace(friendlyName);

        var keyData = Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting));
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var secret = secretStore.ReadAsync().GetAwaiter().GetResult();
            if (secret.Metadata?.ResourceVersion is null)
            {
                throw new InvalidDataException("The Data Protection Secret has no resource version.");
            }

            var data = secret.Data is null
                ? new Dictionary<string, byte[]>(StringComparer.Ordinal)
                : new Dictionary<string, byte[]>(secret.Data, StringComparer.Ordinal);

            if (data.TryGetValue(friendlyName, out var existing))
            {
                var existingElement = XElement.Parse(Encoding.UTF8.GetString(existing));
                if (XNode.DeepEquals(existingElement, element))
                {
                    return;
                }

                throw new InvalidDataException(
                    $"The Data Protection Secret already contains different key material for '{friendlyName}'.");
            }

            data.Add(friendlyName, keyData);
            secret.Data = data;

            try
            {
                secretStore.ReplaceAsync(secret).GetAwaiter().GetResult();
                return;
            }
            catch (KubernetesSecretConflictException)
            {
            }
        }

        throw new InvalidOperationException(
            $"Could not store Data Protection key '{friendlyName}' after {MaxWriteAttempts} concurrent updates.");
    }
}

public sealed class KubernetesDataProtectionOptionsSetup(IXmlRepository repository)
    : IConfigureOptions<KeyManagementOptions>
{
    public void Configure(KeyManagementOptions options) => options.XmlRepository = repository;
}
