using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalFortress.Core;
using DigitalFortress.Web.Browser;
using DigitalFortress.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class SiteUsageTests
{
    private static readonly UserProfileStoreOptions Options = new() { InstanceId = "instance-a", Namespace = "profiles" };
    private static ClaimsPrincipal Alice => UserProfileEndpointTests.Principal("alice");
    private static ClaimsPrincipal Bob => UserProfileEndpointTests.Principal("bob");
    private static readonly SiteInfo Photos = new() { Id = "photos", Name = "Photos" };
    private static long batchClock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Guid NextBatch() =>
        Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Increment(ref batchClock)));

    // @spec SITE-049 SITE-050 K8S-033
    [Fact]
    public async Task Record_StoresSourceQualifiedCountsInAScopedUsageResourceExactlyOnce()
    {
        var client = new ResourceClient();
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, client), Options);
        var batch = NextBatch();
        var increments = new Dictionary<string, int> { ["managed:photos"] = 2, ["personal:notes"] = 1 };

        var first = await service.RecordAsync(Alice, batch, increments);
        var replay = await service.RecordAsync(Alice, batch, increments);

        Assert.Equal(2, first["managed:photos"]);
        Assert.Equal(first, replay);
        var (key, resource) = Assert.Single(client.Resources);
        Assert.Equal("profiles", key.Namespace);
        Assert.StartsWith("usage-", key.Name);
        Assert.Equal("DigitalFortressUserUsage", resource["kind"]!.GetValue<string>());
        var spec = resource["spec"]!.AsObject();
        Assert.Equal("instance-a", spec["instanceId"]!.GetValue<string>());
        Assert.Equal([batch.ToString("D")], spec["operations"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.DoesNotContain("https://", resource.ToJsonString());
        Assert.Empty(await service.GetAsync(Bob));
    }

    // @spec SITE-049
    [Fact]
    public async Task Store_EvictsLowestCountsSaturatesAndKeepsRecentOperations()
    {
        var client = new ResourceClient();
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, client), Options);
        for (var block = 0; block < 6; block++)
        {
            var increments = Enumerable.Range(block * 100, 100)
                .ToDictionary(index => $"managed:s{index:D3}", index => index < 2 ? 1 : 2);
            await service.RecordAsync(Alice, NextBatch(), increments);
        }
        for (var index = 0; index < 130; index++)
            await service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:big"] = 10_000 });
        var key = client.Resources.Keys.Single();
        client.Resources[key]["spec"]!["counts"]!["managed:big"] = int.MaxValue - 1;
        await service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:big"] = 10 });

        var counts = await service.GetAsync(Alice);
        Assert.Equal(500, counts.Count);
        Assert.Equal(int.MaxValue, counts["managed:big"]);
        Assert.DoesNotContain("managed:s000", counts.Keys);
        Assert.DoesNotContain("managed:s001", counts.Keys);
        Assert.Contains("managed:s599", counts.Keys);
        Assert.Equal(128, client.Resources.Single().Value["spec"]!["operations"]!.AsArray().Count);
    }

    // @spec SITE-049 SITE-050
    [Fact]
    public async Task Service_RejectsUnknownBatchesNoNewerThanEvictedOnes()
    {
        var client = new ResourceClient();
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, client), Options);
        var photos = new Dictionary<string, int> { ["managed:photos"] = 1 };
        var older = NextBatch();
        var lost = NextBatch();
        await service.RecordAsync(Alice, lost, photos);
        for (var index = 0; index < 128; index++)
            await service.RecordAsync(Alice, NextBatch(), photos);

        var replay = await Assert.ThrowsAsync<UserProfileRequestException>(() => service.RecordAsync(Alice, lost, photos));
        Assert.Equal(409, replay.StatusCode);
        await Assert.ThrowsAsync<UserProfileRequestException>(() => service.RecordAsync(Alice, older, photos));
        Assert.Equal(129, (await service.GetAsync(Alice))["managed:photos"]);
        Assert.Equal(130, (await service.RecordAsync(Alice, NextBatch(), photos))["managed:photos"]);
    }

    // @spec SITE-053
    [Fact]
    public async Task Store_RetriesConcurrentChangesWithoutLosingIncrementsAndGivesUpAfterFiveRetries()
    {
        var client = new ResourceClient();
        var store = new KubernetesUserSiteUsageStore(Options, client);
        var service = new UserSiteUsageService(store, Options);
        await service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 1 });
        client.BeforeReplace = () =>
        {
            client.BeforeReplace = null;
            service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 10 }).GetAwaiter().GetResult();
        };
        var counts = await service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 100 });
        Assert.Equal(111, counts["managed:photos"]);

        client.AlwaysConflict = true;
        var attempts = client.ReplaceAttempts;
        await Assert.ThrowsAsync<UserProfileConflictException>(() =>
            service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 1 }));
        Assert.Equal(6, client.ReplaceAttempts - attempts);
    }

    // @spec SITE-053
    [Fact]
    public async Task Store_ReportsUnavailableAndInvalidDataWithoutOverwriting()
    {
        var unconfigured = new UserSiteUsageService(
            new KubernetesUserSiteUsageStore(new UserProfileStoreOptions(), new ResourceClient()), Options);
        await Assert.ThrowsAsync<UserProfileUnavailableException>(() => unconfigured.GetAsync(Alice));

        var client = new ResourceClient();
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, client), Options);
        await service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 1 });
        var key = client.Resources.Keys.Single();
        foreach (var corrupt in new Action<JsonObject>[]
        {
            spec => spec["instanceId"] = "instance-b",
            spec => spec["counts"] = new JsonObject { ["photos"] = 1 },
            spec => spec["counts"] = new JsonObject { ["managed:photos"] = 0 },
            spec => spec["operations"] = new JsonArray((JsonNode)"not-a-uuid"),
            spec => spec["evictedThrough"] = -1
        })
        {
            var resource = JsonNode.Parse(client.Resources[key].ToJsonString())!.AsObject();
            corrupt(resource["spec"]!.AsObject());
            client.Resources[key] = resource;
            var replaced = client.ReplaceAttempts;
            await Assert.ThrowsAsync<UserProfileDataException>(() => service.GetAsync(Alice));
            await Assert.ThrowsAsync<UserProfileDataException>(() =>
                service.RecordAsync(Alice, NextBatch(), new Dictionary<string, int> { ["managed:photos"] = 1 }));
            Assert.Equal(replaced, client.ReplaceAttempts);
        }
    }

    // @spec SITE-050
    [Fact]
    public async Task Service_RejectsInvalidBatches()
    {
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, new ResourceClient()), Options);
        foreach (var (id, values) in new (Guid, Dictionary<string, int>)[]
        {
            (Guid.Empty, new() { ["managed:a"] = 1 }),
            (Guid.NewGuid(), new() { ["managed:a"] = 1 }),
            (NextBatch(), new()),
            (NextBatch(), Enumerable.Range(0, 101).ToDictionary(index => $"managed:{index}", _ => 1)),
            (NextBatch(), new() { ["managed:a"] = 0 }),
            (NextBatch(), new() { ["managed:a"] = 10_001 }),
            (NextBatch(), new() { ["photos"] = 1 }),
            (NextBatch(), new() { ["managed:"] = 1 }),
            (NextBatch(), new() { ["managed:a\nb"] = 1 }),
            (NextBatch(), new() { ["managed:" + new string('a', 257)] = 1 })
        })
        {
            var error = await Assert.ThrowsAsync<UserProfileRequestException>(() => service.RecordAsync(Alice, id, values));
            Assert.Equal(400, error.StatusCode);
        }
    }

    // @spec SITE-052
    [Fact]
    public async Task Service_ClearDoesNotAllowReplaysToRestoreCounts()
    {
        var service = new UserSiteUsageService(new KubernetesUserSiteUsageStore(Options, new ResourceClient()), Options);
        var batchId = NextBatch();
        var batch = new Dictionary<string, int> { ["managed:photos"] = 2 };
        Assert.Equal(2, (await service.RecordAsync(Alice, batchId, batch))["managed:photos"]);
        Assert.Equal(2, (await service.RecordAsync(Alice, batchId, batch))["managed:photos"]);

        await service.ClearAsync(Alice);
        Assert.Empty(await service.GetAsync(Alice));
        Assert.Empty(await service.RecordAsync(Alice, batchId, batch));
    }

    // @spec UX-036 UX-037
    [Fact]
    public async Task Launches_AreCountedImmediatelyAndBatchedWithoutPersonalSites()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        model.RecordLaunch(Photos);
        model.RecordLaunch(new SiteInfo { Id = "notes", Name = "Notes", Source = SiteSource.Personal });

        Assert.Empty(store.Batches);
        Assert.Equal(2, model.CountFor(Photos));
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(time.Timers).Due);

        time.FireAll();
        var batch = Assert.Single(store.Batches);
        Assert.Equal(new Dictionary<string, int> { ["managed:photos"] = 2 }, batch.Increments);
        Assert.Equal(2, model.CountFor(Photos));
        Assert.Empty(time.Timers);
    }

    // @spec UX-037
    [Fact]
    public async Task FailedBatches_RetryWithTheSameIdAndBackoffWhileShowingUnsavedCounts()
    {
        var (model, store, time) = await Model();
        store.Failures = 7;
        model.RecordLaunch(Photos);
        var delays = new List<TimeSpan>();
        for (var attempt = 0; attempt < 7; attempt++)
        {
            delays.Add(Assert.Single(time.Timers).Due);
            time.FireAll();
            Assert.Equal("Most Used counts are not saved yet. Retrying.", model.SyncError);
            model.RecordLaunch(Photos);
        }
        Assert.Equal([3, 3, 6, 12, 24, 48, 60], delays.Select(delay => (int)delay.TotalSeconds));
        Assert.Equal(8, model.CountFor(Photos));
        time.FireAll();
        Assert.Null(model.SyncError);
        Assert.Single(store.Attempts.Distinct());
        Assert.Equal(8, store.Attempts.Count);
        Assert.Equal(1, Assert.Single(store.Batches).Increments["managed:photos"]);
        time.FireAll();
        Assert.Equal(8, model.CountFor(Photos));
        Assert.Equal(2, store.Batches.Count);
    }

    // @spec UX-038
    [Fact]
    public async Task AccountChanges_DiscardPendingLaunchesAndUnavailableStorageKeepsLaunchesWorking()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        await model.RefreshAsync(Bob);
        Assert.Equal(0, model.CountFor(Photos));
        time.FireAll();
        Assert.Empty(store.Batches);

        var unavailable = new BrowserSiteUsage(
            new UserSiteUsageService(new KubernetesUserSiteUsageStore(new UserProfileStoreOptions(), new ResourceClient()), Options),
            NullLogger<BrowserSiteUsage>.Instance, time);
        await unavailable.RefreshAsync(Alice);
        unavailable.RecordLaunch(Photos);
        Assert.Equal("Most Used counts are unavailable for this account. Launches still work.", unavailable.Error);
        Assert.Equal(0, unavailable.CountFor(Photos));
        Assert.Empty(time.Timers);
    }

    // @spec UX-039
    [Fact]
    public async Task ClearCounts_RemovesStoredAndPendingCounts()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        time.FireAll();
        model.RecordLaunch(Photos);
        await model.ClearCountsAsync();
        Assert.Equal(0, model.CountFor(Photos));
        time.FireAll();
        Assert.Single(store.Batches);
        Assert.Empty(await store.Service.GetAsync(Alice));
    }

    // @spec UX-038
    [Fact]
    public async Task TransientLoadFailures_KeepQueuedLaunchesForTheSameAccount()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        store.GetFailure = new UserProfileUnavailableException("Could not connect.", new HttpRequestException());
        await model.RefreshAsync(Alice);

        Assert.StartsWith("Most Used counts could not be loaded.", model.Error);
        Assert.Equal(1, model.CountFor(Photos));
        store.GetFailure = null;
        time.FireAll();
        Assert.Equal(1, Assert.Single(store.Batches).Increments["managed:photos"]);
        await model.RefreshAsync();
        Assert.Null(model.Error);
        Assert.Equal(1, model.CountFor(Photos));
    }

    // @spec UX-037 UX-039
    [Fact]
    public async Task ClearCounts_WaitsForASavingBatchSoItsResponseCannotRestoreCounts()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        var hold = store.Hold = new();
        time.FireAll();
        var clear = model.ClearCountsAsync();
        hold.SetResult();
        await clear;

        Assert.Single(store.Batches);
        Assert.Equal(0, model.CountFor(Photos));
        Assert.Empty(await store.Service.GetAsync(Alice));
    }

    // @spec UX-037
    [Fact]
    public async Task Disposal_WaitsForASavingBatchThenFlushesNewerLaunches()
    {
        var (model, store, time) = await Model();
        model.RecordLaunch(Photos);
        var hold = store.Hold = new();
        time.FireAll();
        model.RecordLaunch(Photos);
        var dispose = model.DisposeAsync();
        hold.SetResult();
        await dispose;

        Assert.Equal(2, store.Batches.Count);
        Assert.Equal(2, (await store.Service.GetAsync(Alice))["managed:photos"]);
    }

    // @spec UX-037
    [Fact]
    public async Task Disposal_FlushesPendingLaunches()
    {
        var (model, store, _) = await Model();
        model.RecordLaunch(Photos);
        await model.DisposeAsync();
        Assert.Equal(1, Assert.Single(store.Batches).Increments["managed:photos"]);
    }

    internal static void AddUsage(IServiceCollection services, IReadOnlyDictionary<string, int>? aliceCounts = null)
    {
        var store = new UsageStore();
        if (aliceCounts is not null)
            store.Service.RecordAsync(Alice, NextBatch(), aliceCounts).GetAwaiter().GetResult();
        services.AddSingleton<IUserSiteUsageStore>(store);
        services.AddScoped(_ => new UserSiteUsageService(store, Options));
        services.AddScoped<BrowserSiteUsage>();
    }

    private static async Task<(BrowserSiteUsage Model, UsageStore Store, ManualTime Time)> Model()
    {
        var store = new UsageStore();
        var time = new ManualTime();
        var model = new BrowserSiteUsage(new UserSiteUsageService(store, Options), NullLogger<BrowserSiteUsage>.Instance, time);
        await model.RefreshAsync(Alice);
        return (model, store, time);
    }

    private sealed class UsageStore : IUserSiteUsageStore
    {
        private readonly Dictionary<UserProfileIdentity, UserSiteUsageState> states = [];
        public UsageStore() => Service = new(this, Options);
        public UserSiteUsageService Service { get; }
        public int Failures { get; set; }
        public List<Guid> Attempts { get; } = [];
        public List<(Guid Id, Dictionary<string, int> Increments)> Batches { get; } = [];

        public Exception? GetFailure { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public Task<UserSiteUsageState?> GetAsync(UserProfileIdentity identity, CancellationToken cancellationToken = default) =>
            GetFailure is { } failure
                ? Task.FromException<UserSiteUsageState?>(failure)
                : Task.FromResult(states.TryGetValue(identity, out var state) ? Copy(state) : null);

        public async Task<UserSiteUsageState> UpdateAsync(
            UserProfileIdentity identity, Func<UserSiteUsageState, bool> mutate, CancellationToken cancellationToken = default)
        {
            if (Hold is { } hold)
            {
                Hold = null;
                await hold.Task;
            }
            var state = states.TryGetValue(identity, out var stored) ? Copy(stored) : new UserSiteUsageState();
            var operations = state.Operations.Count;
            var before = new Dictionary<string, int>(state.Counts);
            if (!mutate(state)) return state;
            if (state.Operations.Count > operations)
            {
                var id = Guid.Parse(state.Operations[^1]);
                Attempts.Add(id);
                if (Failures > 0)
                {
                    Failures--;
                    throw new UserProfileUnavailableException("Unavailable");
                }
                Batches.Add((id, state.Counts.ToDictionary(pair => pair.Key, pair => pair.Value - before.GetValueOrDefault(pair.Key))
                    .Where(pair => pair.Value > 0).ToDictionary()));
            }
            states[identity] = Copy(state);
            return state;
        }

        private static UserSiteUsageState Copy(UserSiteUsageState source)
        {
            var copy = new UserSiteUsageState();
            foreach (var (key, value) in source.Counts) copy.Counts[key] = value;
            copy.Operations.AddRange(source.Operations);
            copy.EvictedThrough = source.EvictedThrough;
            return copy;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public List<Timer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state), dueTime);
            Timers.Add(timer);
            return timer;
        }

        public void FireAll()
        {
            foreach (var timer in Timers.ToArray())
            {
                Timers.Remove(timer);
                timer.Fire();
            }
        }

        internal sealed class Timer(ManualTime owner, Action callback, TimeSpan due) : ITimer
        {
            public TimeSpan Due { get; } = due;
            public void Fire() => callback();
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => owner.Timers.Remove(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ResourceClient : IUserProfileResourceClient
    {
        private int version;
        public Dictionary<(string Namespace, string Name), JsonObject> Resources { get; } = [];
        public Action? BeforeReplace { get; set; }
        public bool AlwaysConflict { get; set; }
        public int ReplaceAttempts { get; private set; }

        public Task<JsonElement?> GetAsync(string @namespace, string name, CancellationToken cancellationToken) =>
            Task.FromResult(Resources.TryGetValue((@namespace, name), out var resource)
                ? (JsonElement?)JsonSerializer.SerializeToElement(resource)
                : null);

        public Task<JsonElement> CreateAsync(string @namespace, JsonElement resource, CancellationToken cancellationToken)
        {
            var name = resource.GetProperty("metadata").GetProperty("name").GetString()!;
            if (Resources.ContainsKey((@namespace, name)))
                throw new UserProfileConflictException("The usage resource already exists.");
            return Task.FromResult(Store(@namespace, name, resource));
        }

        public Task<JsonElement> ReplaceAsync(string @namespace, string name, JsonElement resource, CancellationToken cancellationToken)
        {
            ReplaceAttempts++;
            BeforeReplace?.Invoke();
            if (AlwaysConflict || Resources[(@namespace, name)]["metadata"]!["resourceVersion"]!.GetValue<string>() !=
                resource.GetProperty("metadata").GetProperty("resourceVersion").GetString())
                throw new UserProfileConflictException("The usage resource changed.");
            return Task.FromResult(Store(@namespace, name, resource));
        }

        private JsonElement Store(string @namespace, string name, JsonElement resource)
        {
            var node = JsonNode.Parse(resource.GetRawText())!.AsObject();
            node["metadata"]!["resourceVersion"] = (++version).ToString();
            Resources[(@namespace, name)] = node;
            return JsonSerializer.SerializeToElement(node);
        }
    }
}
