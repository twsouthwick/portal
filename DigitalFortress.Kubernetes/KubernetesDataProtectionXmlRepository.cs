using System.Net;
using System.Text;
using System.Xml.Linq;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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

// @spec RUNTIME-007 RUNTIME-008 RUNTIME-009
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

// @spec RUNTIME-007 RUNTIME-008 RUNTIME-009
public sealed class KubernetesDataProtectionXmlRepository : IXmlRepository
{
    private const int MaxWriteAttempts = 5;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private readonly IKubernetesSecretStore _secretStore;
    private readonly TimeSpan _requestTimeout;
    private readonly ILogger<KubernetesDataProtectionXmlRepository> _logger;

    public KubernetesDataProtectionXmlRepository(IKubernetesSecretStore secretStore)
        : this(secretStore, DefaultRequestTimeout, NullLogger<KubernetesDataProtectionXmlRepository>.Instance)
    {
    }

    public KubernetesDataProtectionXmlRepository(IKubernetesSecretStore secretStore, TimeSpan requestTimeout)
        : this(secretStore, requestTimeout, NullLogger<KubernetesDataProtectionXmlRepository>.Instance)
    {
    }

    public KubernetesDataProtectionXmlRepository(
        IKubernetesSecretStore secretStore,
        TimeSpan requestTimeout,
        ILogger<KubernetesDataProtectionXmlRepository> logger)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(logger);
        if (requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        _secretStore = secretStore;
        _requestTimeout = requestTimeout;
        _logger = logger;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var secret = ReadSecret();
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
            var secret = ReadSecret();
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
                ReplaceSecret(secret);
                return;
            }
            catch (KubernetesSecretConflictException)
            {
            }
        }

        throw new InvalidOperationException(
            $"Could not store Data Protection key '{friendlyName}' after {MaxWriteAttempts} concurrent updates.");
    }

    private V1Secret ReadSecret() =>
        RunRequest("read", cancellationToken => _secretStore.ReadAsync(cancellationToken));

    private void ReplaceSecret(V1Secret secret) =>
        RunRequest("replace", cancellationToken => _secretStore.ReplaceAsync(secret, cancellationToken));

    private T RunRequest<T>(string operation, Func<CancellationToken, Task<T>> request)
    {
        using var cancellation = new CancellationTokenSource(_requestTimeout);
        try
        {
            return request(cancellation.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested)
        {
            var timeoutException = new TimeoutException(
                $"Data Protection Secret {operation} did not complete within {_requestTimeout}.",
                exception);
            _logger.LogError(timeoutException, "Data Protection Secret {Operation} timed out.", operation);
            throw timeoutException;
        }
        catch (Exception exception) when (exception is not KubernetesSecretConflictException)
        {
            _logger.LogError(exception, "Data Protection Secret {Operation} failed.", operation);
            throw;
        }
    }

    private void RunRequest(string operation, Func<CancellationToken, Task> request) =>
        RunRequest(operation, async cancellationToken =>
        {
            await request(cancellationToken);
            return true;
        });
}

public sealed class KubernetesDataProtectionOptionsSetup(IXmlRepository repository)
    : IConfigureOptions<KeyManagementOptions>
{
    public void Configure(KeyManagementOptions options) => options.XmlRepository = repository;
}
