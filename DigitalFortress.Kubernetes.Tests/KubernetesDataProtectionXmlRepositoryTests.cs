using System.Xml.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using DigitalFortress.Core;
using DigitalFortress.Kubernetes;
using Xunit;

namespace DigitalFortress.Kubernetes.Tests;

public sealed class KubernetesDataProtectionXmlRepositoryTests
{
    // @spec RUNTIME-007
    [Fact]
    public void GetAllElements_ReturnsAllStoredKeyDocuments()
    {
        var store = new InMemorySecretStore(new V1Secret
        {
            Metadata = new V1ObjectMeta { ResourceVersion = "1" },
            Data = new Dictionary<string, byte[]>
            {
                ["key-one"] = Encoding.UTF8.GetBytes("<key id=\"one\" />"),
                ["key-two"] = Encoding.UTF8.GetBytes("<key id=\"two\" />")
            }
        });
        var repository = new KubernetesDataProtectionXmlRepository(store);

        var elements = repository.GetAllElements();

        Assert.Equal(["one", "two"], elements.Select(element => (string?)element.Attribute("id")).Order());
    }

    // @spec RUNTIME-007
    [Fact]
    public void StoreElement_PreservesExistingKeysAndUsesFriendlyName()
    {
        var store = new InMemorySecretStore(new V1Secret
        {
            Metadata = new V1ObjectMeta { ResourceVersion = "1" },
            Data = new Dictionary<string, byte[]>
            {
                ["key-existing"] = Encoding.UTF8.GetBytes("<key id=\"existing\" />")
            }
        });
        var repository = new KubernetesDataProtectionXmlRepository(store);

        repository.StoreElement(XElement.Parse("<key id=\"new\" />"), "key-new");

        Assert.Equal("<key id=\"existing\" />", Encoding.UTF8.GetString(store.Secret.Data["key-existing"]));
        Assert.Equal("<key id=\"new\" />", Encoding.UTF8.GetString(store.Secret.Data["key-new"]));
    }

    // @spec RUNTIME-008
    [Fact]
    public void StoreElement_RetriesConflictAndPreservesConcurrentWrites()
    {
        var store = new InMemorySecretStore(new V1Secret
        {
            Metadata = new V1ObjectMeta { ResourceVersion = "1" },
            Data = new Dictionary<string, byte[]>
            {
                ["key-existing"] = Encoding.UTF8.GetBytes("<key id=\"existing\" />")
            }
        })
        {
            AddConcurrentWriteOnNextReplace = true
        };
        var repository = new KubernetesDataProtectionXmlRepository(store);

        repository.StoreElement(XElement.Parse("<key id=\"new\" />"), "key-new");

        Assert.Equal("<key id=\"existing\" />", Encoding.UTF8.GetString(store.Secret.Data["key-existing"]));
        Assert.Equal("<key id=\"concurrent\" />", Encoding.UTF8.GetString(store.Secret.Data["key-concurrent"]));
        Assert.Equal("<key id=\"new\" />", Encoding.UTF8.GetString(store.Secret.Data["key-new"]));
        Assert.Equal(2, store.ReplaceAttempts);
    }

    // @spec RUNTIME-008
    [Fact]
    public void StoreElement_ReportsFailureAfterExhaustingConflictRetries()
    {
        var store = new InMemorySecretStore(new V1Secret
        {
            Metadata = new V1ObjectMeta { ResourceVersion = "1" },
            Data = new Dictionary<string, byte[]>()
        })
        {
            ConflictOnEveryReplace = true
        };
        var repository = new KubernetesDataProtectionXmlRepository(store);

        var exception = Assert.Throws<InvalidOperationException>(
            () => repository.StoreElement(XElement.Parse("<key id=\"new\" />"), "key-new"));

        Assert.Contains("after 5 concurrent updates", exception.Message);
        Assert.Equal(5, store.ReplaceAttempts);
    }

    // @spec RUNTIME-007
    [Fact]
    public async Task KubernetesSecretStore_ReadsConfiguredSecretFromItsNamespace()
    {
        var handler = new KubernetesSecretHandler(HttpStatusCode.OK, SecretResponse);
        var store = CreateKubernetesStore(handler);

        var secret = await store.ReadAsync();

        Assert.Equal("keyring", secret.Metadata.Name);
        Assert.Equal("apps", secret.Metadata.NamespaceProperty);
        Assert.Equal("1", secret.Metadata.ResourceVersion);
        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.Equal("/api/v1/namespaces/apps/secrets/keyring", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    // @spec RUNTIME-007
    [Fact]
    public async Task KubernetesSecretStore_ReadMapsNotFoundToConfiguredSecretError()
    {
        var handler = new KubernetesSecretHandler(HttpStatusCode.NotFound, StatusResponse(404, "NotFound"));
        var store = CreateKubernetesStore(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadAsync());

        Assert.Contains("apps/keyring", exception.Message);
        Assert.IsType<k8s.Autorest.HttpOperationException>(exception.InnerException);
    }

    // @spec RUNTIME-007
    [Fact]
    public async Task KubernetesSecretStore_ReplacesSecretUsingNamespacedApi()
    {
        var handler = new KubernetesSecretHandler(HttpStatusCode.OK, SecretResponse);
        var store = CreateKubernetesStore(handler);
        var secret = new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = "keyring",
                NamespaceProperty = "apps",
                ResourceVersion = "1"
            },
            Data = new Dictionary<string, byte[]>
            {
                ["key-one"] = Encoding.UTF8.GetBytes("<key id=\"one\" />")
            }
        };

        await store.ReplaceAsync(secret);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("/api/v1/namespaces/apps/secrets/keyring", request.RequestUri!.AbsolutePath);
        Assert.Contains("\"resourceVersion\":\"1\"", handler.RequestBodies.Single());
        Assert.Contains("key-one", handler.RequestBodies.Single());
    }

    // @spec RUNTIME-008
    [Fact]
    public async Task KubernetesSecretStore_MapsConflictToRetryableConflictException()
    {
        var handler = new KubernetesSecretHandler(HttpStatusCode.Conflict, StatusResponse(409, "Conflict"));
        var store = CreateKubernetesStore(handler);

        var exception = await Assert.ThrowsAsync<KubernetesSecretConflictException>(
            () => store.ReplaceAsync(new V1Secret
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "keyring",
                    NamespaceProperty = "apps",
                    ResourceVersion = "1"
                }
            }));

        Assert.Contains("changed concurrently", exception.Message);
        Assert.IsType<k8s.Autorest.HttpOperationException>(exception.InnerException);
    }

    // @spec RUNTIME-007
    [Fact]
    public void GetAllElements_PropagatesConfiguredSecretFailures()
    {
        var exception = new InvalidOperationException("Secret is unavailable.");
        var repository = new KubernetesDataProtectionXmlRepository(new FailingSecretStore(exception));

        var actual = Assert.Throws<InvalidOperationException>(() => repository.GetAllElements());

        Assert.Same(exception, actual);
    }

    // @spec RUNTIME-009
    [Fact]
    public void GetAllElements_CancelsSecretReadAfterConfiguredTimeout()
    {
        var store = new DelayedSecretStore(delayRead: true);
        var repository = new KubernetesDataProtectionXmlRepository(
            store, TimeSpan.FromMilliseconds(20));

        var exception = Assert.Throws<TimeoutException>(() => repository.GetAllElements());

        Assert.Contains("did not complete", exception.Message);
        Assert.True(store.ReadCancellationToken.IsCancellationRequested);
    }

    // @spec RUNTIME-009
    [Fact]
    public void StoreElement_CancelsSecretWriteAfterConfiguredTimeout()
    {
        var store = new DelayedSecretStore(delayRead: false);
        var repository = new KubernetesDataProtectionXmlRepository(
            store, TimeSpan.FromMilliseconds(20));

        var exception = Assert.Throws<TimeoutException>(
            () => repository.StoreElement(XElement.Parse("<key id=\"new\" />"), "key-new"));

        Assert.Contains("did not complete", exception.Message);
        Assert.True(store.ReplaceCancellationToken.IsCancellationRequested);
    }

    // @spec RUNTIME-007
    [Fact]
    public void StoreElement_PropagatesConfiguredSecretWriteFailures()
    {
        var exception = new InvalidOperationException("Secret cannot be updated.");
        var repository = new KubernetesDataProtectionXmlRepository(new WriteFailingSecretStore(exception));

        var actual = Assert.Throws<InvalidOperationException>(
            () => repository.StoreElement(XElement.Parse("<key id=\"new\" />"), "key-new"));

        Assert.Same(exception, actual);
    }

    // @spec RUNTIME-007
    [Fact]
    public void DataProtectionProvider_UsesConfiguredSecretRepository()
    {
        var store = new InMemorySecretStore(new V1Secret
        {
            Metadata = new V1ObjectMeta { ResourceVersion = "1" },
            Data = new Dictionary<string, byte[]>()
        });
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("repository-test");
        services.AddSingleton<IXmlRepository>(new KubernetesDataProtectionXmlRepository(store));
        services.AddSingleton<KubernetesDataProtectionOptionsSetup>();
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(
            provider => provider.GetRequiredService<KubernetesDataProtectionOptionsSetup>());
        using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

        var protectedValue = protector.Protect("payload");

        Assert.Equal("payload", protector.Unprotect(protectedValue));
        Assert.NotEmpty(store.Secret.Data);
    }

    private sealed class FailingSecretStore(Exception exception) : IKubernetesSecretStore
    {
        public Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<V1Secret>(exception);

        public Task ReplaceAsync(V1Secret secret, CancellationToken cancellationToken = default) =>
            Task.FromException(exception);
    }

    private sealed class WriteFailingSecretStore(Exception exception) : IKubernetesSecretStore
    {
        public Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new V1Secret
            {
                Metadata = new V1ObjectMeta { ResourceVersion = "1" },
                Data = new Dictionary<string, byte[]>()
            });

        public Task ReplaceAsync(V1Secret secret, CancellationToken cancellationToken = default) =>
            Task.FromException(exception);
    }

    private sealed class DelayedSecretStore(bool delayRead) : IKubernetesSecretStore
    {
        public CancellationToken ReadCancellationToken { get; private set; }
        public CancellationToken ReplaceCancellationToken { get; private set; }

        public async Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadCancellationToken = cancellationToken;
            if (delayRead)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }

            return new V1Secret
            {
                Metadata = new V1ObjectMeta { ResourceVersion = "1" },
                Data = new Dictionary<string, byte[]>()
            };
        }

        public async Task ReplaceAsync(
            V1Secret secret,
            CancellationToken cancellationToken = default)
        {
            ReplaceCancellationToken = cancellationToken;
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private sealed class InMemorySecretStore(V1Secret secret) : IKubernetesSecretStore
    {
        public V1Secret Secret { get; private set; } = Clone(secret);
        public int ReplaceAttempts { get; private set; }
        public bool AddConcurrentWriteOnNextReplace { get; init; }
        public bool ConflictOnEveryReplace { get; init; }

        public Task<V1Secret> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Clone(Secret));

        public Task ReplaceAsync(
            V1Secret secret,
            CancellationToken cancellationToken = default)
        {
            ReplaceAttempts++;
            if (ConflictOnEveryReplace || AddConcurrentWriteOnNextReplace && ReplaceAttempts == 1)
            {
                Secret.Data["key-concurrent"] = Encoding.UTF8.GetBytes("<key id=\"concurrent\" />");
                Secret.Metadata.ResourceVersion = "2";
                throw new KubernetesSecretConflictException("Secret changed concurrently.");
            }

            if (secret.Metadata.ResourceVersion != Secret.Metadata.ResourceVersion)
            {
                throw new KubernetesSecretConflictException("Secret changed concurrently.");
            }

            Secret = Clone(secret);
            Secret.Metadata.ResourceVersion = "3";
            return Task.CompletedTask;
        }

        private static V1Secret Clone(V1Secret secret) => new()
        {
            Metadata = new V1ObjectMeta
            {
                Name = secret.Metadata.Name,
                NamespaceProperty = secret.Metadata.NamespaceProperty,
                ResourceVersion = secret.Metadata.ResourceVersion
            },
            Data = secret.Data is null
                ? null
                : secret.Data.ToDictionary(item => item.Key, item => item.Value.ToArray()),
            Type = secret.Type
        };
    }

    private const string SecretResponse =
        """{"apiVersion":"v1","kind":"Secret","metadata":{"name":"keyring","namespace":"apps","resourceVersion":"1"},"data":{}}""";

    private static KubernetesSecretStore CreateKubernetesStore(KubernetesSecretHandler handler) =>
        new(new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" }, handler), "apps", "keyring");

    private static string StatusResponse(int code, string reason) =>
        $$"""{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"{{reason}}","code":{{code}}}""";

    private sealed class KubernetesSecretHandler(HttpStatusCode status, string responseBody) : DelegatingHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
