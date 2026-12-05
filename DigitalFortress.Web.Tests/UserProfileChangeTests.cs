using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DigitalFortress.Kubernetes;
using DigitalFortress.Web.Services;
using k8s;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class UserProfileChangeTests
{
    private static readonly UserProfileIdentity Alice = new("https://identity.test", "alice");
    private static readonly UserProfileIdentity Bob = new("https://identity.test", "bob");
    private static readonly UserProfileStoreOptions Options = new() { InstanceId = "instance-a", Namespace = "profiles" };
    private static readonly JsonElement EmptyProfile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");

    // @spec SITE-045 SITE-048 AUTH-038 AUTH-039
    [Fact]
    public async Task SubscriptionsAreBoundToInstanceIssuerAndSubjectAndAreDisposed()
    {
        var cluster = new ProfileCluster();
        var hub = new UserProfileChangeHub();
        hub.SetAvailable(true);
        var provider = new KubernetesUserProfileProvider(Options, cluster, hub);
        var otherInstance = new KubernetesUserProfileProvider(
            new UserProfileStoreOptions { InstanceId = "instance-b", Namespace = "profiles" }, cluster, hub);
        var saved = await provider.CreateAsync(Alice, EmptyProfile);
        var name = cluster.NameFor(saved.Generation);

        using var alice = provider.Subscribe(Alice);
        using var secondAlice = provider.Subscribe(Alice);
        using var bob = provider.Subscribe(Bob);
        using var otherIssuer = provider.Subscribe(new("https://other.test", "alice"));
        using var otherScope = otherInstance.Subscribe(Alice);
        foreach (var subscription in new[] { alice, secondAlice, bob, otherIssuer, otherScope })
            Assert.Equal(UserProfileChange.Changed, await Next(subscription));

        hub.Notify(name);
        Assert.Equal(UserProfileChange.Changed, await Next(alice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondAlice));
        await AssertNoSignal(bob, otherIssuer, otherScope);

        alice.Dispose();
        hub.Notify(name);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => alice.ReadAsync().AsTask());
        Assert.Equal(UserProfileChange.Changed, await Next(secondAlice));
        await AssertNoSignal(bob, otherIssuer, otherScope);
    }

    // @spec SITE-045 SITE-046
    [Fact]
    public async Task ProfileCreationAndDeletionNotifyOnlyTheMatchingAccount()
    {
        var cluster = new ProfileCluster();
        var hub = new UserProfileChangeHub();
        var provider = new KubernetesUserProfileProvider(Options, cluster, hub);
        await using var watcher = await StartWatcher(cluster, hub);
        await cluster.WaitForWatchers(1);
        using var alice = provider.Subscribe(Alice);
        using var bob = provider.Subscribe(Bob);
        Assert.Equal(UserProfileChange.Changed, await Next(alice));
        Assert.Equal(UserProfileChange.Changed, await Next(bob));

        var saved = await provider.CreateAsync(Alice, EmptyProfile);
        Assert.Equal(UserProfileChange.Changed, await Next(alice));
        await AssertNoSignal(bob);

        cluster.Delete(cluster.NameFor(saved.Generation));
        Assert.Equal(UserProfileChange.Changed, await Next(alice));
        await AssertNoSignal(bob);
        Assert.Null(await provider.GetAsync(Alice));
    }

    // @spec SITE-048
    [Fact]
    public async Task BurstsAreCoalescedAndRateLimitedPerSubscription()
    {
        var cluster = new ProfileCluster();
        var hub = new UserProfileChangeHub();
        hub.SetAvailable(true);
        var provider = new KubernetesUserProfileProvider(Options, cluster, hub);
        var saved = await provider.CreateAsync(Alice, EmptyProfile);
        var name = cluster.NameFor(saved.Generation);
        using var subscription = provider.Subscribe(Alice);
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));

        var elapsed = Stopwatch.StartNew();
        for (var index = 0; index < 10_000; index++) hub.Notify(name);
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));
        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(240), $"Delivered too quickly: {elapsed.Elapsed}.");
        await AssertNoSignal(subscription);
    }

    // @spec SITE-045 SITE-046 SITE-047 K8S-031 AUTH-040
    [Fact]
    public async Task TwoProviderInstancesObserveWritesAndRecoverAfterAnExpiredCursor()
    {
        var cluster = new ProfileCluster { PageSize = 1 };
        var firstHub = new UserProfileChangeHub();
        var secondHub = new UserProfileChangeHub();
        var first = new KubernetesUserProfileProvider(Options, cluster, firstHub);
        var second = new KubernetesUserProfileProvider(Options, cluster, secondHub);
        await first.CreateAsync(Alice, EmptyProfile);
        await first.CreateAsync(Bob, EmptyProfile);

        cluster.BlockLists();
        using var firstAlice = first.Subscribe(Alice);
        using var secondAlice = second.Subscribe(Alice);
        using var secondBob = second.Subscribe(Bob);
        await using var firstWatcher = await StartWatcher(cluster, firstHub);
        await using var secondWatcher = await StartWatcher(cluster, secondHub);
        Assert.Equal(UserProfileChange.Unavailable, await Next(firstAlice));
        Assert.Equal(UserProfileChange.Unavailable, await Next(secondAlice));
        Assert.Equal(UserProfileChange.Unavailable, await Next(secondBob));
        cluster.ReleaseLists();
        await cluster.WaitForWatchers(2);
        Assert.Equal(UserProfileChange.Changed, await Next(firstAlice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondAlice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondBob));
        Assert.Contains(cluster.Lists, list => list.ContinueToken is not null);
        Assert.All(cluster.Lists, list => Assert.Equal("profiles", list.Key.Namespace));
        Assert.All(cluster.Watches, watch => Assert.Equal("profiles", watch.Key.Namespace));

        var current = (await first.GetAsync(Alice))!;
        var updated = await second.UpdateAsync(Alice, current.Generation,
            Json("""{"schemaVersion":1,"settings":{"hideOfflineApps":true},"sites":{}}"""), null);
        Assert.Equal(UserProfileChange.Changed, await Next(firstAlice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondAlice));
        await AssertNoSignal(secondBob);

        cluster.BlockLists();
        cluster.ExpireWatches();
        Assert.Equal(UserProfileChange.Unavailable, await Next(firstAlice));
        Assert.Equal(UserProfileChange.Unavailable, await Next(secondAlice));
        Assert.Equal(UserProfileChange.Unavailable, await Next(secondBob));
        await first.UpdateAsync(Alice, updated.Generation,
            Json("""{"schemaVersion":1,"settings":{"hideOfflineApps":false},"sites":{}}"""), null);
        cluster.ReleaseLists();
        await cluster.WaitForWatchers(2);
        Assert.Equal(UserProfileChange.Changed, await Next(firstAlice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondAlice));
        Assert.Equal(UserProfileChange.Changed, await Next(secondBob));
        var refreshed = (await second.GetAsync(Alice))!;
        Assert.False(refreshed.Profile.GetProperty("settings").GetProperty("hideOfflineApps").GetBoolean());
        Assert.NotEqual(updated.Generation, refreshed.Generation);
    }

    // @spec SITE-045 SITE-046 AUTH-040
    [Fact]
    public async Task SubscriptionBeforeReadCatchesAConcurrentWriteAndStaleEtagCannotOverwriteIt()
    {
        var cluster = new ProfileCluster();
        var hub = new UserProfileChangeHub();
        var firstProvider = new KubernetesUserProfileProvider(Options, cluster, hub);
        var secondProvider = new KubernetesUserProfileProvider(Options, cluster, new UserProfileChangeHub());
        var first = new UserProfileService(firstProvider, Options);
        var second = new UserProfileService(secondProvider, Options);
        await using var watcher = await StartWatcher(cluster, hub);
        await cluster.WaitForWatchers(1);
        using var subscription = first.Subscribe(UserProfileEndpointTests.Principal("alice"));
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));

        cluster.PauseNextRead();
        var reading = first.GetAsync(UserProfileEndpointTests.Principal("alice"));
        await cluster.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = await second.GetAsync(UserProfileEndpointTests.Principal("alice"));
        var written = await second.PatchAsync(UserProfileEndpointTests.Principal("alice"), before.ETag,
            Json("""{"settings":{"hideOfflineApps":true}}"""));
        cluster.ReleaseRead();
        var stale = await reading;
        Assert.NotEqual(written.ETag, stale.ETag);
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));
        Assert.Equal(written.ETag, (await first.GetAsync(UserProfileEndpointTests.Principal("alice"))).ETag);
        var conflict = await Assert.ThrowsAsync<UserProfileRequestException>(() =>
            first.PatchAsync(UserProfileEndpointTests.Principal("alice"), stale.ETag,
                Json("""{"settings":{"hideOfflineApps":false}}""")));
        Assert.Equal(412, conflict.StatusCode);
    }

    // @spec SITE-042 SITE-045 SITE-046
    [Fact]
    public async Task ConcurrentProvidersAllowOnlyOneWriterAndBothWatchersObserveIt()
    {
        var cluster = new ProfileCluster();
        var firstHub = new UserProfileChangeHub();
        var secondHub = new UserProfileChangeHub();
        var first = new KubernetesUserProfileProvider(Options, cluster, firstHub);
        var second = new KubernetesUserProfileProvider(Options, cluster, secondHub);
        var initial = await first.CreateAsync(Alice, EmptyProfile);
        await using var firstWatcher = await StartWatcher(cluster, firstHub);
        await using var secondWatcher = await StartWatcher(cluster, secondHub);
        await cluster.WaitForWatchers(2);
        using var firstSubscription = first.Subscribe(Alice);
        using var secondSubscription = second.Subscribe(Alice);
        Assert.Equal(UserProfileChange.Changed, await Next(firstSubscription));
        Assert.Equal(UserProfileChange.Changed, await Next(secondSubscription));

        cluster.SynchronizeNextTwoReads();
        var results = await Task.WhenAll(
            TryUpdate(first, initial.Generation, true),
            TryUpdate(second, initial.Generation, false));
        Assert.Single(results, succeeded => succeeded);
        Assert.Equal(UserProfileChange.Changed, await Next(firstSubscription));
        Assert.Equal(UserProfileChange.Changed, await Next(secondSubscription));
    }

    // @spec SITE-046 SITE-047 K8S-031
    [Fact]
    public async Task NormalWatchCloseResumesFromBookmarkWithoutAnnouncingAnOutage()
    {
        var cluster = new ProfileCluster();
        var hub = new UserProfileChangeHub();
        var provider = new KubernetesUserProfileProvider(Options, cluster, hub);
        await using var watcher = await StartWatcher(cluster, hub);
        await cluster.WaitForWatchers(1);
        using var subscription = provider.Subscribe(Alice);
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));

        var cursor = cluster.BookmarkAndCloseWatches();
        await cluster.WaitForWatchRequests(2);
        Assert.Equal(cursor, cluster.Watches.Last().Cursor);
        await AssertNoSignal(subscription);

        cluster.BlockLists();
        cluster.FailWatches();
        Assert.Equal(UserProfileChange.Unavailable, await Next(subscription));
        cluster.ReleaseLists();
        Assert.Equal(UserProfileChange.Changed, await Next(subscription));
    }

    // @spec SITE-046 K8S-031
    [Fact]
    public async Task RepeatedQuickWatchClosesBackOffEvenWhenTheyContainBookmarks()
    {
        var client = new QuicklyClosingProfileWatch();
        using var watcher = new KubernetesUserProfileWatcher(Options, client, new UserProfileChangeHub(),
            NullLogger<KubernetesUserProfileWatcher>.Instance,
            new KubernetesUserProfileWatcherOptions
            {
                InitialRetryDelay = TimeSpan.FromMilliseconds(250),
                MaxRetryDelay = TimeSpan.FromMilliseconds(250)
            });
        await watcher.StartAsync(default);
        try
        {
            var delay = await client.SecondWatchDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(delay >= TimeSpan.FromMilliseconds(180), $"Reconnected too quickly: {delay}.");
        }
        finally
        {
            await watcher.StopAsync(default);
        }
    }

    private static async Task<bool> TryUpdate(KubernetesUserProfileProvider provider, string generation, bool value)
    {
        try
        {
            await provider.UpdateAsync(Alice, generation, JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                settings = new { hideOfflineApps = value },
                sites = new JsonObject()
            }), null);
            return true;
        }
        catch (UserProfileConflictException)
        {
            return false;
        }
    }

    private static async Task<UserProfileChange> Next(UserProfileChangeSubscription subscription)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await subscription.ReadAsync(timeout.Token);
    }

    private static async Task AssertNoSignal(params UserProfileChangeSubscription[] subscriptions)
    {
        await Task.WhenAll(subscriptions.Select(async subscription =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscription.ReadAsync(timeout.Token).AsTask());
        }));
    }

    private static async Task<WatcherHandle> StartWatcher(ProfileCluster cluster, UserProfileChangeHub hub)
    {
        var watcher = new KubernetesUserProfileWatcher(Options, cluster, hub,
            NullLogger<KubernetesUserProfileWatcher>.Instance,
            new KubernetesUserProfileWatcherOptions
            {
                InitialRetryDelay = TimeSpan.FromMilliseconds(10),
                MaxRetryDelay = TimeSpan.FromMilliseconds(50)
            });
        await watcher.StartAsync(default);
        return new(watcher);
    }

    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    private sealed class WatcherHandle(KubernetesUserProfileWatcher watcher) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await watcher.StopAsync(default);
            watcher.Dispose();
        }
    }

    private sealed class QuicklyClosingProfileWatch : IKubernetesResourceClient
    {
        private long _closedAt;
        public TaskCompletionSource<TimeSpan> SecondWatchDelay { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<KubernetesResourcePage> ListAsync(
            KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken) =>
            Task.FromResult(new KubernetesResourcePage([], "1", null));

        public async IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
            KubernetesResourceKey key, string resourceVersion, int timeoutSeconds,
            [EnumeratorCancellation] CancellationToken cancellationToken, Action? onConnected = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_closedAt != 0) SecondWatchDelay.TrySetResult(Stopwatch.GetElapsedTime(_closedAt));
            onConnected?.Invoke();
            await Task.Yield();
            yield return new KubernetesResourceEvent(WatchEventType.Bookmark,
                Json("""{"metadata":{"resourceVersion":"1"}}"""));
            _closedAt = Stopwatch.GetTimestamp();
        }
    }

    private sealed class ProfileCluster : IUserProfileResourceClient, IKubernetesResourceClient
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, JsonElement> _resources = [];
        private readonly List<Channel<object>> _watchers = [];
        private readonly List<(long Version, KubernetesResourceEvent Event)> _history = [];
        private long _version;
        private TaskCompletionSource? _listGate;
        private TaskCompletionSource? _readGate;
        private bool _pauseNextRead;
        private TaskCompletionSource? _twoReads;
        private int _readsRemaining;

        public int PageSize { get; init; } = int.MaxValue;
        public List<(KubernetesResourceKey Key, string? ContinueToken)> Lists { get; } = [];
        public List<(KubernetesResourceKey Key, string Cursor)> Watches { get; } = [];
        public TaskCompletionSource ReadCaptured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BlockLists() => _listGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseLists() => _listGate!.TrySetResult();
        public void PauseNextRead()
        {
            _readGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseNextRead = true;
        }
        public void ReleaseRead() => _readGate!.TrySetResult();
        public void SynchronizeNextTwoReads()
        {
            _twoReads = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _readsRemaining = 2;
        }

        public string NameFor(string generation)
        {
            lock (_gate)
                return _resources.Values.Single(value =>
                    value.GetProperty("spec").GetProperty("generation").GetString() == generation)
                    .GetProperty("metadata").GetProperty("name").GetString()!;
        }

        public async Task<JsonElement?> GetAsync(string @namespace, string name, CancellationToken cancellationToken)
        {
            JsonElement? result;
            Task? wait = null;
            lock (_gate)
            {
                result = _resources.GetValueOrDefault(name);
                if (result?.ValueKind == JsonValueKind.Undefined) result = null;
                if (_pauseNextRead)
                {
                    _pauseNextRead = false;
                    wait = _readGate!.Task;
                    ReadCaptured.TrySetResult();
                }
                else if (_readsRemaining > 0)
                {
                    wait = _twoReads!.Task;
                    if (--_readsRemaining == 0) _twoReads.TrySetResult();
                }
            }
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            return result;
        }

        public Task<JsonElement> CreateAsync(string @namespace, JsonElement resource, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var name = resource.GetProperty("metadata").GetProperty("name").GetString()!;
                if (_resources.ContainsKey(name)) throw new UserProfileConflictException("Create race.");
                return Task.FromResult(Store(name, resource, WatchEventType.Added));
            }
        }

        public Task<JsonElement> ReplaceAsync(
            string @namespace, string name, JsonElement resource, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_resources.TryGetValue(name, out var current) ||
                    current.GetProperty("metadata").GetProperty("resourceVersion").GetString() !=
                    resource.GetProperty("metadata").GetProperty("resourceVersion").GetString())
                    throw new UserProfileConflictException("Update race.");
                return Task.FromResult(Store(name, resource, WatchEventType.Modified));
            }
        }

        private JsonElement Store(string name, JsonElement resource, WatchEventType type)
        {
            var value = JsonNode.Parse(resource.GetRawText())!.AsObject();
            value["metadata"]!["resourceVersion"] = (++_version).ToString();
            var stored = JsonSerializer.SerializeToElement(value);
            _resources[name] = stored;
            var change = new KubernetesResourceEvent(type, stored);
            _history.Add((_version, change));
            foreach (var watcher in _watchers) watcher.Writer.TryWrite(change);
            return stored;
        }

        public void Delete(string name)
        {
            lock (_gate)
            {
                var resource = _resources[name];
                _resources.Remove(name);
                var value = JsonNode.Parse(resource.GetRawText())!.AsObject();
                value["metadata"]!["resourceVersion"] = (++_version).ToString();
                var change = new KubernetesResourceEvent(WatchEventType.Deleted, JsonSerializer.SerializeToElement(value));
                _history.Add((_version, change));
                foreach (var watcher in _watchers) watcher.Writer.TryWrite(change);
            }
        }

        public async Task<KubernetesResourcePage> ListAsync(
            KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken)
        {
            var gate = _listGate;
            if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
            lock (_gate)
            {
                Lists.Add((key, continueToken));
                var offset = continueToken is null ? 0 : int.Parse(continueToken);
                var values = _resources.Values.Skip(offset).Take(PageSize).ToArray();
                var next = offset + values.Length < _resources.Count ? (offset + values.Length).ToString() : null;
                return new(values, _version.ToString(), next);
            }
        }

        public async IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
            KubernetesResourceKey key, string resourceVersion, int timeoutSeconds,
            [EnumeratorCancellation] CancellationToken cancellationToken, Action? onConnected = null)
        {
            var channel = Channel.CreateUnbounded<object>();
            lock (_gate)
            {
                Watches.Add((key, resourceVersion));
                foreach (var (_, change) in _history.Where(entry => entry.Version > long.Parse(resourceVersion)))
                    channel.Writer.TryWrite(change);
                _watchers.Add(channel);
                onConnected?.Invoke();
            }
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken))
                {
                    if (item is Exception exception) throw exception;
                    yield return (KubernetesResourceEvent)item;
                }
            }
            finally
            {
                lock (_gate) _watchers.Remove(channel);
            }
        }

        public void ExpireWatches()
        {
            lock (_gate)
            {
                foreach (var watcher in _watchers)
                    watcher.Writer.TryWrite(new KubernetesResourceEvent(WatchEventType.Error, Json("""{"code":410}""")));
            }
        }

        public string BookmarkAndCloseWatches()
        {
            lock (_gate)
            {
                var cursor = (++_version).ToString();
                var bookmark = new KubernetesResourceEvent(WatchEventType.Bookmark,
                    JsonSerializer.SerializeToElement(new { metadata = new { resourceVersion = cursor } }));
                foreach (var watcher in _watchers)
                {
                    watcher.Writer.TryWrite(bookmark);
                    watcher.Writer.TryComplete();
                }
                return cursor;
            }
        }

        public void FailWatches()
        {
            lock (_gate)
                foreach (var watcher in _watchers) watcher.Writer.TryWrite(new IOException("Watch unavailable."));
        }

        public async Task WaitForWatchers(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (_gate)
                    if (_watchers.Count == count) return;
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task WaitForWatchRequests(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (_gate)
                    if (Watches.Count >= count) return;
                await Task.Delay(10, timeout.Token);
            }
        }
    }
}
