using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

public enum KubernetesResourceKind
{
    DigitalFortressSite,
    ConfigMap,
    Pod,
    UserProfile
}

/// <summary>
/// Identifies a site, named ConfigMap, label-selected pod, or namespaced profile list/watch subscription.
/// </summary>
public readonly record struct KubernetesResourceKey(KubernetesResourceKind Kind, string? Namespace = null, string? Name = null)
{
    public static KubernetesResourceKey Sites { get; } = new(KubernetesResourceKind.DigitalFortressSite);

    public override string ToString() => Namespace is null ? Kind.ToString() : $"{Kind} '{Namespace}/{Name}'";
}

public sealed record KubernetesResourcePage(IReadOnlyList<JsonElement> Items, string? ResourceVersion, string? ContinueToken);

public readonly record struct KubernetesResourceEvent(WatchEventType Type, JsonElement Object);

/// <summary>
/// Lists and watches the raw Kubernetes resources used by the live catalog and profiles.
/// </summary>
public interface IKubernetesResourceClient
{
    Task<KubernetesResourcePage> ListAsync(
        KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken);

    IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
        KubernetesResourceKey key, string resourceVersion, int timeoutSeconds, CancellationToken cancellationToken,
        Action? onConnected = null);
}

/// <summary>
/// Thrown when an API watch reports an error event other than resource-version expiry.
/// </summary>
public sealed class KubernetesWatchException(string message) : Exception(message);

/// <summary>
/// Raised when a watch cursor has expired and the subscription must relist.
/// </summary>
public sealed class KubernetesResourceExpiredException(string message) : Exception(message);

// @spec SITE-031 SITE-032 SITE-033 K8S-031
public sealed class KubernetesResourceClient : IKubernetesResourceClient
{
    internal const string Group = "digitalfortress.swick.app";
    internal const string Version = "v1alpha1";
    internal const string Plural = "digitalfortresssites";
    internal const string ProfilePlural = "digitalfortressuserprofiles";
    private const int PageSize = 500;
    private const int ProfilePageSize = 50;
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
            KubernetesResourceKind.UserProfile =>
                await kubernetes.CustomObjects.ListNamespacedCustomObjectAsync<JsonElement>(
                    Group, Version, key.Namespace, ProfilePlural,
                    continueParameter: continueToken, limit: ProfilePageSize, cancellationToken: cancellationToken),
            KubernetesResourceKind.ConfigMap => JsonDocument.Parse(KubernetesJson.Serialize(
                await kubernetes.CoreV1.ListNamespacedConfigMapAsync(
                    key.Namespace, continueParameter: continueToken, fieldSelector: FieldSelector(key),
                    limit: PageSize, cancellationToken: cancellationToken))).RootElement,
            KubernetesResourceKind.Pod => JsonDocument.Parse(KubernetesJson.Serialize(
                await kubernetes.CoreV1.ListNamespacedPodAsync(
                    key.Namespace, continueParameter: continueToken, labelSelector: key.Name,
                    limit: PageSize, cancellationToken: cancellationToken))).RootElement,
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, null)
        };

        if (list.ValueKind != JsonValueKind.Object ||
            !list.TryGetProperty("items", out var items) ||
            items.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null) ||
            key.Kind is KubernetesResourceKind.Pod or KubernetesResourceKind.UserProfile && items.ValueKind != JsonValueKind.Array)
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
        [EnumeratorCancellation] CancellationToken cancellationToken, Action? onConnected = null)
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
                    await OpenWatchAsync(kubernetes.CustomObjects.ListClusterCustomObjectWithHttpMessagesAsync<object>(
                        Group, Version, Plural, allowWatchBookmarks: true, resourceVersion: resourceVersion,
                        timeoutSeconds: timeoutSeconds, watch: true, cancellationToken: cancellationToken),
                        OnError, onConnected, cancellationToken),
                KubernetesResourceKind.UserProfile =>
                    await OpenWatchAsync(kubernetes.CustomObjects.ListNamespacedCustomObjectWithHttpMessagesAsync<object>(
                        Group, Version, key.Namespace, ProfilePlural, allowWatchBookmarks: true,
                        resourceVersion: resourceVersion, timeoutSeconds: timeoutSeconds, watch: true,
                        cancellationToken: cancellationToken), OnError, onConnected, cancellationToken),
                KubernetesResourceKind.ConfigMap =>
                    await OpenWatchAsync(kubernetes.CoreV1.ListNamespacedConfigMapWithHttpMessagesAsync(
                        key.Namespace, allowWatchBookmarks: true, fieldSelector: FieldSelector(key),
                        resourceVersion: resourceVersion, timeoutSeconds: timeoutSeconds, watch: true,
                        cancellationToken: cancellationToken), OnError, onConnected, cancellationToken),
                KubernetesResourceKind.Pod =>
                    await OpenWatchAsync(kubernetes.CoreV1.ListNamespacedPodWithHttpMessagesAsync(
                        key.Namespace, allowWatchBookmarks: true, labelSelector: key.Name,
                        resourceVersion: resourceVersion, timeoutSeconds: timeoutSeconds, watch: true,
                        cancellationToken: cancellationToken), OnError, onConnected, cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(key), key, null)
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

    // The compatibility watcher decodes all three envelopes through reflection.
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Watcher<KubernetesObject>.WatchEvent))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Watcher<JsonElement>.WatchEvent))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Watcher<k8s.Models.V1Status>.WatchEvent))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(KubernetesObject))]
    private static async Task<IAsyncEnumerable<(WatchEventType, JsonElement)>> OpenWatchAsync<T>(
        Task<HttpOperationResponse<T>> request, Action<Exception> onError, Action? onConnected,
        CancellationToken cancellationToken)
    {
        var response = await request;
        onConnected?.Invoke();
#pragma warning disable CS0618 // Generated watch APIs cannot preserve raw events and response-header connection notification.
        return Task.FromResult(response).WatchAsync<JsonElement, T>(onError, cancellationToken);
#pragma warning restore CS0618
    }

    private static string FieldSelector(KubernetesResourceKey key) => $"metadata.name={key.Name}";

    private IKubernetes GetClient()
    {
        lock (_clientLock)
        {
            return _kubernetes ??= _kubernetesFactory();
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
