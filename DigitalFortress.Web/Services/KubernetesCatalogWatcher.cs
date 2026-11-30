using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using k8s;
using Microsoft.Extensions.Logging.Abstractions;

namespace DigitalFortress.Web.Services;

public sealed class KubernetesCatalogWatcherOptions
{
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);
    public int WatchTimeoutSeconds { get; init; } = 300;
}

/// <summary>
/// Keeps the Kubernetes catalog snapshot synchronized by listing and watching sites and their named dependencies.
/// </summary>
// @spec SITE-030 SITE-031 SITE-032 SITE-033
public sealed class KubernetesCatalogWatcher(
    KubernetesCatalogSnapshotStore store,
    IKubernetesResourceClient client,
    ISiteStatusProvider<KubernetesDigitalFortressSiteResource>? statusProvider = null,
    ILogger<KubernetesCatalogWatcher>? logger = null,
    KubernetesCatalogWatcherOptions? options = null) : BackgroundService
{
    private static readonly TimeSpan QuickCloseThreshold = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logger ?? NullLogger<KubernetesCatalogWatcher>.Instance;
    private readonly KubernetesCatalogWatcherOptions _options = options ?? new();
    private readonly ISiteStatusProvider<KubernetesDigitalFortressSiteResource> _statusProvider =
        statusProvider ?? new KubernetesSiteStatusProvider(logger);
    private readonly Channel<Signal> _signals = Channel.CreateBounded<Signal>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly Dictionary<KubernetesResourceKey, Subscription> _subscriptions = [];
    private readonly List<Subscription> _retired = [];
    private CancellationToken _stopping;
    private string? _fingerprint;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        Ensure(KubernetesResourceKey.Sites);
        try
        {
            while (await _signals.Reader.WaitToReadAsync(stoppingToken))
            {
                List<TaskCompletionSource>? reconciled = null;
                while (_signals.Reader.TryRead(out var signal))
                {
                    Apply(signal);
                    if (signal.Reconciled is { } completion)
                    {
                        (reconciled ??= []).Add(completion);
                    }
                }

                await ReconcileAsync(stoppingToken);
                if (reconciled is not null)
                {
                    foreach (var completion in reconciled)
                    {
                        completion.TrySetResult();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            var all = _subscriptions.Values.Concat(_retired).ToArray();
            foreach (var subscription in all)
            {
                subscription.Cancellation.Cancel();
            }
            await Task.WhenAll(all.Select(subscription => subscription.Task)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            foreach (var subscription in all)
            {
                subscription.Cancellation.Dispose();
            }
            _subscriptions.Clear();
            _retired.Clear();
        }
    }

    private void Ensure(KubernetesResourceKey key)
    {
        if (_subscriptions.ContainsKey(key))
        {
            return;
        }

        var subscription = new Subscription(key, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
        _subscriptions.Add(key, subscription);
        subscription.Task = Task.Run(() => RunAsync(subscription, subscription.Cancellation.Token));
    }

    // @spec SITE-032
    private void Retain(KubernetesResourceKind kind, IReadOnlySet<KubernetesResourceKey> keys)
    {
        foreach (var key in keys)
        {
            Ensure(key);
        }

        foreach (var (key, subscription) in _subscriptions.Where(entry => entry.Key.Kind == kind && !keys.Contains(entry.Key)).ToArray())
        {
            _subscriptions.Remove(key);
            subscription.Cancellation.Cancel();
            _retired.Add(subscription);
        }
        _retired.RemoveAll(subscription =>
        {
            if (!subscription.Task.IsCompleted)
            {
                return false;
            }
            subscription.Cancellation.Dispose();
            return true;
        });
    }

    // @spec SITE-031 SITE-033
    private async Task RunAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        var delay = _options.InitialRetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var items = new List<JsonElement>();
                string? resourceVersion = null;
                string? continueToken = null;
                do
                {
                    var page = await client.ListAsync(subscription.Key, continueToken, cancellationToken);
                    items.AddRange(page.Items);
                    resourceVersion = page.ResourceVersion;
                    continueToken = page.ContinueToken;
                }
                while (continueToken is not null);

                if (string.IsNullOrEmpty(resourceVersion))
                {
                    throw new InvalidDataException($"Kubernetes returned a {subscription.Key} list without a resourceVersion.");
                }

                await _signals.Writer.WriteAsync(new Signal(subscription, SignalKind.Synced, Items: items), cancellationToken);

                while (true)
                {
                    var started = Stopwatch.StartNew();
                    var received = false;
                    try
                    {
                        await foreach (var change in client.WatchAsync(
                            subscription.Key, resourceVersion, _options.WatchTimeoutSeconds, cancellationToken))
                        {
                            received = true;
                            if (change.Type == WatchEventType.Error)
                            {
                                throw GetStatusCode(change.Object) == 410
                                    ? new KubernetesResourceExpiredException($"The {subscription.Key} watch expired.")
                                    : new KubernetesWatchException($"The {subscription.Key} watch reported an error.");
                            }

                            resourceVersion = GetMetadataString(change.Object, "resourceVersion") ?? resourceVersion;
                            if (change.Type != WatchEventType.Bookmark)
                            {
                                await _signals.Writer.WriteAsync(
                                    new Signal(subscription, SignalKind.Event, Type: change.Type, Object: change.Object),
                                    cancellationToken);
                            }
                        }
                    }
                    catch (KubernetesResourceExpiredException exception)
                    {
                        _logger.LogInformation("The {Resource} watch expired; relisting.", subscription.Key);
                        var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        await _signals.Writer.WriteAsync(
                            new Signal(subscription, SignalKind.Failed, Error: exception, Reconciled: reconciled), cancellationToken);
                        await reconciled.Task.WaitAsync(cancellationToken);
                        break;
                    }

                    if (!received && started.Elapsed < QuickCloseThreshold)
                    {
                        await Task.Delay(Jitter(delay), cancellationToken);
                        delay = Next(delay);
                    }
                    else
                    {
                        delay = _options.InitialRetryDelay;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to synchronize {Resource}; retrying.", subscription.Key);
                try
                {
                    await _signals.Writer.WriteAsync(new Signal(subscription, SignalKind.Failed, Error: exception), cancellationToken);
                    await Task.Delay(Jitter(delay), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                delay = Next(delay);
            }
        }
    }

    private TimeSpan Next(TimeSpan delay) =>
        TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxRetryDelay.Ticks));

    private TimeSpan Jitter(TimeSpan delay) =>
        TimeSpan.FromTicks(Math.Min((long)(delay.Ticks * (0.8 + Random.Shared.NextDouble() * 0.4)), _options.MaxRetryDelay.Ticks));

    // @spec SITE-031 SITE-032
    private void Apply(Signal signal)
    {
        var subscription = signal.Owner;
        if (!_subscriptions.TryGetValue(subscription.Key, out var current) || !ReferenceEquals(current, subscription))
        {
            return;
        }

        switch (signal.Kind)
        {
            case SignalKind.Synced:
                subscription.Items.Clear();
                var index = 0;
                foreach (var item in signal.Items!)
                {
                    subscription.Items[GetItemKey(item, index++)] = item;
                }
                subscription.Synced = true;
                subscription.Error = null;
                break;
            case SignalKind.Event when subscription.Synced:
                var key = GetItemKey(signal.Object, -1);
                if (signal.Type == WatchEventType.Deleted)
                {
                    if (subscription.Items.TryGetValue(key, out var existing) &&
                        GetMetadataString(existing, "uid") is var storedUid &&
                        GetMetadataString(signal.Object, "uid") is var deletedUid &&
                        (storedUid is null || deletedUid is null || storedUid == deletedUid))
                    {
                        subscription.Items.Remove(key);
                    }
                }
                else
                {
                    subscription.Items[key] = signal.Object;
                }
                break;
            case SignalKind.Failed:
                subscription.Synced = false;
                subscription.Error = signal.Error;
                break;
        }
    }

    // @spec SITE-022 SITE-023 SITE-025 SITE-030 SITE-032 SITE-033 SITE-035
    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var sites = _subscriptions[KubernetesResourceKey.Sites];
        if (sites.Error is { } siteError)
        {
            PublishUnavailable(siteError);
            return;
        }
        if (!sites.Synced)
        {
            return;
        }

        try
        {
            var resources = new List<(KubernetesDigitalFortressSiteResource Resource, JsonElement Raw)>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, item) in sites.Items.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                var resource = item.Deserialize<KubernetesDigitalFortressSiteResource>(KubernetesDigitalFortressProvider.JsonOptions)
                    ?? throw new InvalidDataException("Kubernetes returned an invalid DigitalFortressSite.");
                var spec = KubernetesDigitalFortressProvider.ValidateSiteSpec(resource);
                if (!ids.Add(spec.Id))
                {
                    throw new InvalidDataException($"Duplicate DigitalFortressSite id '{spec.Id}'.");
                }
                resources.Add((resource, item));
            }

            var workloadKeys = resources
                .Where(site => site.Resource.Spec!.WorkloadRef is not null)
                .ToDictionary(site => site.Resource, site => KubernetesSiteStatusProvider.GetWorkloadKey(site.Resource));
            foreach (var kind in WorkloadKinds)
            {
                Retain(kind, workloadKeys.Values.Where(key => key.Kind == kind).ToHashSet());
            }
            if (!DependenciesReady(workloadKeys.Values))
            {
                PublishSynchronizing();
                return;
            }

            var available = new List<(KubernetesDigitalFortressSiteResource Resource, JsonElement Raw)>();
            foreach (var site in resources)
            {
                var resource = site.Resource;
                if (workloadKeys.TryGetValue(resource, out var workloadKey))
                {
                    resource = new KubernetesDigitalFortressSiteResource
                    {
                        Metadata = resource.Metadata,
                        Spec = resource.Spec,
                        Workload = new KubernetesWorkloadObservation(FindNamed(_subscriptions[workloadKey]))
                    };
                }

                if (await _statusProvider.GetSiteStatusAsync(resource, cancellationToken) == SiteStatus.Available)
                {
                    available.Add((resource, site.Raw));
                }
            }

            var contentKeys = available
                .Where(site => site.Resource.Spec!.ContentRef is not null)
                .ToDictionary(site => site.Resource, site => KubernetesDigitalFortressProvider.GetContentKey(site.Resource));
            Retain(KubernetesResourceKind.ConfigMap, contentKeys.Values.ToHashSet());
            if (!DependenciesReady(contentKeys.Values))
            {
                PublishSynchronizing();
                return;
            }

            var siteInfos = new List<SiteInfo>(available.Count);
            var fingerprint = new StringBuilder();
            foreach (var (resource, raw) in available)
            {
                JsonElement? configMap = contentKeys.TryGetValue(resource, out var contentKey)
                    ? FindNamed(_subscriptions[contentKey])
                    : null;
                siteInfos.Add(KubernetesDigitalFortressProvider.BuildSiteInfo(resource, configMap, _logger));
                fingerprint.Append(resource.Metadata?.NamespaceProperty).Append('\n')
                    .Append(raw.TryGetProperty("spec", out var spec) ? spec.GetRawText() : string.Empty).Append('\n')
                    .Append(configMap?.GetRawText()).Append('\n');
            }

            var next = fingerprint.ToString();
            if (store.Current.Status == KubernetesCatalogStatus.Available && next == _fingerprint)
            {
                return;
            }

            _fingerprint = next;
            store.Publish(new KubernetesCatalogState(
                KubernetesCatalogStatus.Available,
                new DigitalFortressDetails("Digital Fortress") { Sites = siteInfos }));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The Kubernetes Digital Fortress catalog is invalid.");
            PublishUnavailable(exception);
        }
    }

    private bool DependenciesReady(IEnumerable<KubernetesResourceKey> keys)
    {
        var ready = true;
        foreach (var key in keys.Distinct())
        {
            var subscription = _subscriptions[key];
            if (subscription.Error is { } error)
            {
                throw new InvalidOperationException($"Failed to synchronize {key}.", error);
            }
            ready &= subscription.Synced;
        }
        return ready;
    }

    private void PublishUnavailable(Exception error)
    {
        _fingerprint = null;
        if (store.Current.Status != KubernetesCatalogStatus.Unavailable)
        {
            store.Publish(new KubernetesCatalogState(KubernetesCatalogStatus.Unavailable, Error: error));
        }
    }

    private void PublishSynchronizing()
    {
        _fingerprint = null;
        if (store.Current.Status != KubernetesCatalogStatus.Synchronizing)
        {
            store.Publish(KubernetesCatalogState.Synchronizing);
        }
    }

    private static JsonElement? FindNamed(Subscription subscription) =>
        subscription.Items.Values
            .Where(item => GetMetadataString(item, "name") == subscription.Key.Name)
            .Select(item => (JsonElement?)item)
            .FirstOrDefault();

    private static readonly KubernetesResourceKind[] WorkloadKinds =
        [KubernetesResourceKind.Deployment, KubernetesResourceKind.StatefulSet, KubernetesResourceKind.ReplicaSet];

    private static string GetItemKey(JsonElement item, int index)
    {
        var name = GetMetadataString(item, "name");
        return name is null ? $"#{index}" : $"{GetMetadataString(item, "namespace")}/{name}";
    }

    private static string? GetMetadataString(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
        metadata.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetStatusCode(JsonElement status) =>
        status.ValueKind == JsonValueKind.Object &&
        status.TryGetProperty("code", out var code) && code.TryGetInt32(out var value)
            ? value
            : null;

    private enum SignalKind
    {
        Synced,
        Event,
        Failed
    }

    private sealed record Signal(
        Subscription Owner,
        SignalKind Kind,
        IReadOnlyList<JsonElement>? Items = null,
        WatchEventType Type = default,
        JsonElement Object = default,
        Exception? Error = null,
        TaskCompletionSource? Reconciled = null);

    private sealed class Subscription(KubernetesResourceKey key, CancellationTokenSource cancellation)
    {
        public KubernetesResourceKey Key { get; } = key;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public Dictionary<string, JsonElement> Items { get; } = new(StringComparer.Ordinal);
        public bool Synced { get; set; }
        public Exception? Error { get; set; }
    }
}
