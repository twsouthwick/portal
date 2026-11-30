using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s;
using k8s.Autorest;

namespace DigitalFortress.Web.Services;

public enum KubernetesResourceKind
{
    DigitalFortressSite,
    ConfigMap,
    Deployment,
    StatefulSet,
    ReplicaSet
}

/// <summary>
/// Identifies one list/watch subscription: the cluster-wide site collection or one named namespaced dependency.
/// </summary>
public readonly record struct KubernetesResourceKey(KubernetesResourceKind Kind, string? Namespace = null, string? Name = null)
{
    public static KubernetesResourceKey Sites { get; } = new(KubernetesResourceKind.DigitalFortressSite);

    public override string ToString() => Namespace is null ? Kind.ToString() : $"{Kind} '{Namespace}/{Name}'";
}

public sealed record KubernetesResourcePage(IReadOnlyList<JsonElement> Items, string? ResourceVersion, string? ContinueToken);

public readonly record struct KubernetesResourceEvent(WatchEventType Type, JsonElement Object);

/// <summary>
/// Lists and watches the raw Kubernetes resources used by the live catalog.
/// </summary>
public interface IKubernetesResourceClient
{
    Task<KubernetesResourcePage> ListAsync(
        KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken);

    IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
        KubernetesResourceKey key, string resourceVersion, int timeoutSeconds, CancellationToken cancellationToken);
}

/// <summary>
/// Thrown when an API watch reports an error event other than resource-version expiry.
/// </summary>
public sealed class KubernetesWatchException(string message) : Exception(message);

/// <summary>
/// Raised when a watch cursor has expired and the subscription must relist.
/// </summary>
public sealed class KubernetesResourceExpiredException(string message) : Exception(message);

// @spec SITE-031 SITE-032 SITE-033
public sealed class KubernetesResourceClient : IKubernetesResourceClient
{
    internal const string Group = "digitalfortress.swick.app";
    internal const string Version = "v1alpha1";
    internal const string Plural = "digitalfortresssites";
    private const int PageSize = 500;
    private readonly object _clientLock = new();
    private readonly Func<IKubernetes> _kubernetesFactory;
    private IKubernetes? _kubernetes;

    public KubernetesResourceClient(IKubernetes kubernetes) : this(() => kubernetes)
    {
    }

    public KubernetesResourceClient(Func<IKubernetes> kubernetesFactory)
    {
        _kubernetesFactory = kubernetesFactory;
    }

    public async Task<KubernetesResourcePage> ListAsync(
        KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken)
    {
        var kubernetes = GetClient();
        JsonElement list = key.Kind switch
        {
            KubernetesResourceKind.DigitalFortressSite =>
                await kubernetes.CustomObjects.ListClusterCustomObjectAsync<JsonElement>(
                    Group, Version, Plural,
                    continueParameter: continueToken, limit: PageSize, cancellationToken: cancellationToken),
            KubernetesResourceKind.ConfigMap => JsonDocument.Parse(KubernetesJson.Serialize(
                await kubernetes.CoreV1.ListNamespacedConfigMapAsync(
                    key.Namespace, continueParameter: continueToken, fieldSelector: FieldSelector(key),
                    limit: PageSize, cancellationToken: cancellationToken))).RootElement,
            _ => await kubernetes.CustomObjects.ListNamespacedCustomObjectAsync<JsonElement>(
                "apps", "v1", key.Namespace, WorkloadPlural(key.Kind),
                continueParameter: continueToken, fieldSelector: FieldSelector(key),
                limit: PageSize, cancellationToken: cancellationToken)
        };

        if (list.ValueKind != JsonValueKind.Object ||
            !list.TryGetProperty("items", out var items) ||
            items.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
        {
            throw new InvalidDataException($"Kubernetes returned an invalid {key.Kind} list.");
        }

        string? resourceVersion = null;
        string? next = null;
        if (list.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            resourceVersion = GetString(metadata, "resourceVersion");
            next = GetString(metadata, "continue");
        }

        return new KubernetesResourcePage(
            items.ValueKind == JsonValueKind.Array ? [.. items.EnumerateArray().Select(item => item.Clone())] : [],
            resourceVersion, string.IsNullOrEmpty(next) ? null : next);
    }

    public async IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
        KubernetesResourceKey key, string resourceVersion, int timeoutSeconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var kubernetes = GetClient();
        IAsyncEnumerable<(WatchEventType, JsonElement)> events;
        Exception? error = null;
        void OnError(Exception exception) => error ??= exception;
        try
        {
            events = key.Kind switch
            {
                KubernetesResourceKind.DigitalFortressSite =>
                    kubernetes.CustomObjects.ListClusterCustomObjectWithHttpMessagesAsync<object>(
                        Group, Version, Plural, allowWatchBookmarks: true, resourceVersion: resourceVersion,
                        timeoutSeconds: timeoutSeconds, watch: true, cancellationToken: cancellationToken)
                    .WatchAsync<JsonElement, object>(OnError, cancellationToken),
                KubernetesResourceKind.ConfigMap =>
                    kubernetes.CoreV1.ListNamespacedConfigMapWithHttpMessagesAsync(
                        key.Namespace, allowWatchBookmarks: true, fieldSelector: FieldSelector(key),
                        resourceVersion: resourceVersion, timeoutSeconds: timeoutSeconds, watch: true,
                        cancellationToken: cancellationToken)
                    .WatchAsync<JsonElement, k8s.Models.V1ConfigMapList>(OnError, cancellationToken),
                _ => kubernetes.CustomObjects.ListNamespacedCustomObjectWithHttpMessagesAsync<object>(
                        "apps", "v1", key.Namespace, WorkloadPlural(key.Kind), allowWatchBookmarks: true,
                        fieldSelector: FieldSelector(key), resourceVersion: resourceVersion,
                        timeoutSeconds: timeoutSeconds, watch: true, cancellationToken: cancellationToken)
                    .WatchAsync<JsonElement, object>(OnError, cancellationToken)
            };
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Gone)
        {
            throw new KubernetesResourceExpiredException(exception.Message);
        }

        var enumerator = events.GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool next;
                try
                {
                    next = await enumerator.MoveNextAsync();
                }
                catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Gone)
                {
                    throw new KubernetesResourceExpiredException(exception.Message);
                }

                if (error is not null)
                {
                    throw new KubernetesWatchException($"Failed to read the {key} watch: {error.Message}");
                }

                if (!next)
                {
                    yield break;
                }

                var (type, value) = enumerator.Current;
                yield return new KubernetesResourceEvent(type, value);
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    private static string FieldSelector(KubernetesResourceKey key) => $"metadata.name={key.Name}";

    private IKubernetes GetClient()
    {
        lock (_clientLock)
        {
            return _kubernetes ??= _kubernetesFactory();
        }
    }

    private static string WorkloadPlural(KubernetesResourceKind kind) => kind switch
    {
        KubernetesResourceKind.Deployment => "deployments",
        KubernetesResourceKind.StatefulSet => "statefulsets",
        KubernetesResourceKind.ReplicaSet => "replicasets",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
