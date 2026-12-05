using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using DigitalFortress.Kubernetes;
using k8s;

namespace DigitalFortress.Web.Services;

public enum UserProfileChange
{
    Changed,
    Unavailable
}

/// <summary>
/// Routes generic profile invalidations to subscriptions for one opaque resource name.
/// </summary>
// @spec SITE-045 SITE-047 SITE-048
public sealed class UserProfileChangeHub
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HashSet<UserProfileChangeSubscription>> _subscriptions = new(StringComparer.Ordinal);
    private bool _available;

    internal UserProfileChangeSubscription Subscribe(string resourceName)
    {
        lock (_gate)
        {
            var subscription = new UserProfileChangeSubscription(this, resourceName);
            if (!_subscriptions.TryGetValue(resourceName, out var subscribers))
                _subscriptions.Add(resourceName, subscribers = []);
            subscribers.Add(subscription);
            subscription.Signal();
            return subscription;
        }
    }

    public void SetAvailable(bool available)
    {
        lock (_gate)
        {
            if (_available == available) return;
            _available = available;
            foreach (var subscription in _subscriptions.Values.SelectMany(value => value))
                subscription.Signal();
        }
    }

    public void Notify(string resourceName)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(resourceName, out var subscribers))
                foreach (var subscription in subscribers) subscription.Signal();
        }
    }

    internal UserProfileChange Current
    {
        get
        {
            lock (_gate) return _available ? UserProfileChange.Changed : UserProfileChange.Unavailable;
        }
    }

    internal void Remove(string resourceName, UserProfileChangeSubscription subscription)
    {
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(resourceName, out var subscribers)) return;
            subscribers.Remove(subscription);
            if (subscribers.Count == 0) _subscriptions.Remove(resourceName);
        }
    }
}

/// <summary>
/// A single-reader, bounded notification stream for one account.
/// </summary>
// @spec SITE-048
public sealed class UserProfileChangeSubscription : IDisposable
{
    private static readonly TimeSpan MinimumChangeInterval = TimeSpan.FromMilliseconds(250);
    private readonly UserProfileChangeHub _hub;
    private readonly string _resourceName;
    private readonly Channel<bool> _pending = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private long _lastChanged;
    private bool _hasChanged;
    private int _reading;
    private int _disposed;

    internal UserProfileChangeSubscription(UserProfileChangeHub hub, string resourceName)
    {
        _hub = hub;
        _resourceName = resourceName;
        _lifetimeToken = _lifetime.Token;
    }

    public async ValueTask<UserProfileChange> ReadAsync(CancellationToken cancellationToken = default)
    {
        _lifetimeToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("A profile subscription supports one reader at a time.");

        var consumed = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
            await _pending.Reader.ReadAsync(linked.Token);
            consumed = true;
            while (true)
            {
                var state = _hub.Current;
                var remaining = _hasChanged && state == UserProfileChange.Changed
                    ? MinimumChangeInterval - Stopwatch.GetElapsedTime(_lastChanged)
                    : TimeSpan.Zero;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds))), linked.Token);
                    continue;
                }
                while (_pending.Reader.TryRead(out _)) { }
                state = _hub.Current;
                if (state == UserProfileChange.Changed && _hasChanged &&
                    Stopwatch.GetElapsedTime(_lastChanged) < MinimumChangeInterval)
                    continue;
                linked.Token.ThrowIfCancellationRequested();
                if (state == UserProfileChange.Changed)
                {
                    _lastChanged = Stopwatch.GetTimestamp();
                    _hasChanged = true;
                }
                consumed = false;
                return state;
            }
        }
        catch (OperationCanceledException) when (consumed && !_lifetimeToken.IsCancellationRequested)
        {
            Signal();
            throw;
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    internal void Signal() => _pending.Writer.TryWrite(true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _hub.Remove(_resourceName, this);
        _lifetime.Cancel();
        _pending.Writer.TryComplete();
        _lifetime.Dispose();
    }
}

public sealed class KubernetesUserProfileWatcherOptions
{
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);
    public int WatchTimeoutSeconds { get; init; } = 300;
}

/// <summary>
/// Tracks namespaced profile changes without retaining profile representations.
/// </summary>
// @spec SITE-045 SITE-046 SITE-047 K8S-031
public sealed class KubernetesUserProfileWatcher(
    UserProfileStoreOptions storeOptions,
    IKubernetesResourceClient client,
    UserProfileChangeHub notifications,
    ILogger<KubernetesUserProfileWatcher> logger,
    KubernetesUserProfileWatcherOptions? options = null) : BackgroundService
{
    private static readonly TimeSpan QuickCloseThreshold = TimeSpan.FromSeconds(1);
    private readonly KubernetesUserProfileWatcherOptions _options = options ?? new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var key = new KubernetesResourceKey(KubernetesResourceKind.UserProfile, storeOptions.Namespace!.Trim());
        var delay = _options.InitialRetryDelay;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var cursor = await ListAsync(key, stoppingToken);
                    while (true)
                    {
                        var started = Stopwatch.StartNew();
                        var connected = false;
                        await foreach (var change in client.WatchAsync(key, cursor, _options.WatchTimeoutSeconds,
                            stoppingToken, () =>
                            {
                                connected = true;
                                notifications.SetAvailable(true);
                            }))
                        {
                            if (change.Type == WatchEventType.Error)
                            {
                                throw StatusCode(change.Object) == 410
                                    ? new KubernetesResourceExpiredException("The profile watch cursor expired.")
                                    : new KubernetesWatchException("The profile watch reported an error.");
                            }
                            cursor = Metadata(change.Object, "resourceVersion")
                                ?? throw new InvalidDataException("A profile watch event has no resource version.");
                            if (change.Type == WatchEventType.Bookmark) continue;
                            if (change.Type is not (WatchEventType.Added or WatchEventType.Modified or WatchEventType.Deleted))
                                throw new InvalidDataException("The profile watch returned an unknown event.");
                            var resourceNamespace = Metadata(change.Object, "namespace");
                            var name = Metadata(change.Object, "name");
                            if (resourceNamespace != key.Namespace || string.IsNullOrEmpty(name))
                                throw new InvalidDataException("A profile watch event has invalid metadata.");
                            if (IsProfileName(name)) notifications.Notify(name);
                        }

                        if (!connected)
                            throw new KubernetesWatchException("The profile watch closed before connecting.");
                        if (started.Elapsed < QuickCloseThreshold)
                        {
                            await Task.Delay(Jitter(delay), stoppingToken);
                            delay = Next(delay);
                        }
                        else
                        {
                            delay = _options.InitialRetryDelay;
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (KubernetesResourceExpiredException)
                {
                    logger.LogInformation("The profile watch cursor expired; relisting.");
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Profile change monitoring failed; retrying.");
                }

                notifications.SetAvailable(false);
                await Task.Delay(Jitter(delay), stoppingToken);
                delay = Next(delay);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            notifications.SetAvailable(false);
        }
    }

    private async Task<string> ListAsync(KubernetesResourceKey key, CancellationToken cancellationToken)
    {
        string? cursor = null;
        string? next = null;
        do
        {
            var previous = next;
            var page = await client.ListAsync(key, previous, cancellationToken);
            if (string.IsNullOrEmpty(page.ResourceVersion) ||
                cursor is not null && cursor != page.ResourceVersion)
                throw new InvalidDataException("The profile list has an invalid resource version.");
            cursor = page.ResourceVersion;
            next = page.ContinueToken;
            if (next is not null && next == previous)
                throw new InvalidDataException("The profile list repeated its continuation token.");
        }
        while (next is not null);
        return cursor!;
    }

    private static bool IsProfileName(string name) =>
        name.Length == 72 && name.StartsWith("profile-", StringComparison.Ordinal) &&
        name.AsSpan(8).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string? Metadata(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
        metadata.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString()
            : null;

    private static int? StatusCode(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("code", out var code) &&
        code.TryGetInt32(out var result) ? result : null;

    private TimeSpan Next(TimeSpan delay) =>
        TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxRetryDelay.Ticks));

    private TimeSpan Jitter(TimeSpan delay) =>
        TimeSpan.FromTicks(Math.Min((long)(delay.Ticks * (0.8 + Random.Shared.NextDouble() * 0.4)),
            _options.MaxRetryDelay.Ticks));
}
