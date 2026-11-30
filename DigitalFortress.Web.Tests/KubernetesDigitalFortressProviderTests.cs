using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using k8s;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public class KubernetesDigitalFortressProviderTests
{
    [Fact]
    public void MapDigitalFortressSiteToSiteInfo_MapsSiteMetadataAndApps()
    {
        var siteSpec = new KubernetesDigitalFortressSiteSpec
        {
            Id = "home",
            Name = "Home",
            Description = "Home automation",
            Url = "https://example.test/home",
            Icon = "bi bi-house",
            Categories = ["home"],
            Roles = ["ops"],
            UsageInstructions = "Open the app",
            IsPrivate = true,
            IsInternal = true,
            Apps =
            [
                new KubernetesDigitalFortressAppSpec
                {
                    Name = "Home Assistant",
                    Scheme = "ha://",
                    Store = "google",
                    StoreId = "com.homeassistant"
                }
            ]
        };

        var site = KubernetesDigitalFortressProvider.MapDigitalFortressSiteToSiteInfo(siteSpec);

        Assert.Equal("home", site.Id);
        Assert.Equal("Home", site.Name);
        Assert.Equal("https://example.test/home", site.Url);
        Assert.Equal(["home"], site.Categories);
        Assert.Equal(["ops"], site.Roles);
        Assert.Equal("Open the app", site.UsageInstructions);
        Assert.True(site.IsPrivate);
        Assert.True(site.IsInternal);
        var app = Assert.Single(site.Apps);
        Assert.Equal("Home Assistant", app.Name);
        Assert.Equal("ha://", app.Scheme);
        Assert.Equal(AppStore.Google, app.Store);
        Assert.Equal("com.homeassistant", app.StoreId);
    }

    // @spec SITE-005 SITE-007 SITE-027 SITE-030 SITE-032
    [Fact]
    public async Task Snapshot_ReadsCamelCaseResourcesAndConfigMapContent()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, """
            {"metadata":{"name":"home","namespace":"test-ns"},"spec":{"id":"home","name":"Home","roles":["ops"],
            "isPrivate":true,"usageInstructions":"Hello","apps":[{"name":"App","store":"google","storeId":"app"}],
            "contentRef":{"name":"home-content","key":"logo.png"}}}
            """);
        client.Set(ConfigMap("test-ns", "home-content"),
            """{"metadata":{"name":"home-content","namespace":"test-ns"},"data":{"other.txt":"hidden"},"binaryData":{"logo.png":"AQID"}}""");
        await using var catalog = await CatalogHarness.StartAsync(client);

        var details = await catalog.Provider.GetSiteDetailsAsync();
        Assert.Null(details.HomeNetworkCidrs);
        var site = Assert.Single(details.Sites);

        Assert.Equal("home", site.Id);
        Assert.Equal("Home", site.Name);
        Assert.Equal(["ops"], site.Roles);
        Assert.True(site.IsPrivate);
        Assert.Equal("Hello", site.UsageInstructions);
        Assert.Equal(AppStore.Google, Assert.Single(site.Apps).Store);
        Assert.NotNull(site.Content);
        using var stream = site.Content.GetFileInfo("logo.png").CreateReadStream();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes.ToArray());
        Assert.False(site.Content.GetFileInfo("other.txt").Exists);
        Assert.Same(site, await catalog.Provider.GetSiteAsync("HOME"));
        Assert.Null(await catalog.Provider.GetSiteAsync("missing"));

        var listsBefore = client.Lists.Count;
        await catalog.Provider.GetSiteDetailsAsync();
        await catalog.Provider.GetSiteAsync("home");
        Assert.Equal(listsBefore, client.Lists.Count);
    }

    // @spec SITE-007 SITE-032
    [Fact]
    public async Task Snapshot_ReadsContentInEachResourceNamespace()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites,
            """{"metadata":{"name":"first","namespace":"first-ns"},"spec":{"id":"first","name":"First","contentRef":{"name":"content"}}}""",
            """{"metadata":{"name":"second","namespace":"second-ns"},"spec":{"id":"second","name":"Second","contentRef":{"name":"content"}}}""");
        client.Set(ConfigMap("first-ns", "content"), """{"metadata":{"name":"content"},"data":{"first.txt":"1"}}""");
        client.Set(ConfigMap("second-ns", "content"), """{"metadata":{"name":"content"},"data":{"second.txt":"2"}}""");
        await using var catalog = await CatalogHarness.StartAsync(client);

        var sites = (await catalog.Provider.GetSiteDetailsAsync()).Sites.ToArray();

        Assert.Equal(["first", "second"], sites.Select(site => site.Id));
        Assert.True(sites[0].Content?.GetFileInfo("first.txt").Exists);
        Assert.False(sites[0].Content?.GetFileInfo("second.txt").Exists);
        Assert.True(sites[1].Content?.GetFileInfo("second.txt").Exists);
    }

    // @spec SITE-030 SITE-035
    [Fact]
    public async Task Provider_IsUnavailableUntilSynchronized()
    {
        var provider = new KubernetesDigitalFortressProvider(new KubernetesCatalogSnapshotStore());

        await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(async () => await provider.GetSiteDetailsAsync());
        await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(async () => await provider.GetSiteAsync("home"));
    }

    // @spec SITE-035
    [Fact]
    public async Task EmptyCatalog_IsAuthoritative()
    {
        await using var catalog = await CatalogHarness.StartAsync(new FakeResourceClient());

        Assert.Empty((await catalog.Provider.GetSiteDetailsAsync()).Sites);
    }

    // @spec SITE-007 SITE-035
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ContentReference_RejectsMissingNamespace(string? resourceNamespace)
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, JsonSerializer.Serialize(new
        {
            metadata = new { name = "home", @namespace = resourceNamespace },
            spec = new { id = "home", name = "Home", contentRef = new { name = "content" } }
        }));
        await using var catalog = await CatalogHarness.StartAsync(client, KubernetesCatalogStatus.Unavailable);

        var error = await AssertUnavailableAsync<InvalidDataException>(catalog.Provider);
        Assert.Contains("namespace", error.Message);
        Assert.DoesNotContain(client.Lists, key => key.Kind == KubernetesResourceKind.ConfigMap);
    }

    // @spec SITE-020 SITE-025 SITE-035
    [Fact]
    public async Task CrossNamespaceDuplicates_AreRejected()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites,
            """{"metadata":{"name":"a","namespace":"first-ns"},"spec":{"id":"home","name":"First"}}""",
            """{"metadata":{"name":"b","namespace":"second-ns"},"spec":{"id":"home","name":"Second"}}""");
        await using var catalog = await CatalogHarness.StartAsync(client, KubernetesCatalogStatus.Unavailable);

        var error = await AssertUnavailableAsync<InvalidDataException>(catalog.Provider);
        Assert.Contains("Duplicate DigitalFortressSite id", error.Message);
        await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(async () => await catalog.Provider.GetSiteAsync("home"));
    }

    [Fact]
    public async Task Snapshot_LogsAndIgnoresUnknownAppStore()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites,
            """{"metadata":{"name":"legacy"},"spec":{"id":"legacy","name":"Legacy","apps":[{"name":"App","store":"android","storeId":"app"}]}}""",
            """{"metadata":{"name":"valid"},"spec":{"id":"valid","name":"Valid"}}""");
        var logger = new TestLogger<KubernetesCatalogWatcher>();
        await using var catalog = await CatalogHarness.StartAsync(client, logger: logger);

        var sites = (await catalog.Provider.GetSiteDetailsAsync()).Sites.ToArray();

        Assert.Equal(2, sites.Length);
        Assert.Equal(AppStore.None, Assert.Single(sites[0].Apps).Store);
        Assert.Contains(logger.Warnings, warning => warning.Contains("android") && warning.Contains("legacy"));
    }

    // @spec SITE-031 SITE-034 SITE-036
    [Fact]
    public async Task Watch_AppliesAddModifyAndUidCheckedDelete()
    {
        var client = new FakeResourceClient();
        await using var catalog = await CatalogHarness.StartAsync(client);
        Assert.Empty((await catalog.Provider.GetSiteDetailsAsync()).Sites);

        var token = catalog.Provider.GetChangeToken();
        client.Send(KubernetesResourceKey.Sites, WatchEventType.Added,
            """{"metadata":{"name":"new","namespace":"ns","uid":"1","resourceVersion":"2"},"spec":{"id":"new","name":"New","roles":["admin"]}}""");
        await catalog.WaitForAsync(details => details.Sites.Any());
        Assert.True(token.HasChanged);
        Assert.Equal(["admin"], Assert.Single((await catalog.Provider.GetSiteDetailsAsync()).Sites).Roles);

        client.Send(KubernetesResourceKey.Sites, WatchEventType.Modified,
            """{"metadata":{"name":"new","namespace":"ns","uid":"1","resourceVersion":"3"},"spec":{"id":"new","name":"Renamed"}}""");
        await catalog.WaitForAsync(details => details.Sites.SingleOrDefault()?.Name == "Renamed");

        client.Send(KubernetesResourceKey.Sites, WatchEventType.Deleted,
            """{"metadata":{"name":"new","namespace":"ns","uid":"stale"},"spec":{"id":"new","name":"Renamed"}}""");
        client.Send(KubernetesResourceKey.Sites, WatchEventType.Added,
            """{"metadata":{"name":"marker","namespace":"ns","uid":"2"},"spec":{"id":"marker","name":"Marker"}}""");
        var details = await catalog.WaitForAsync(details => details.Sites.Any(site => site.Id == "marker"));
        Assert.Contains(details.Sites, site => site.Id == "new");

        client.Send(KubernetesResourceKey.Sites, WatchEventType.Deleted,
            """{"metadata":{"name":"new","namespace":"ns","uid":"1"},"spec":{"id":"new","name":"Renamed"}}""");
        details = await catalog.WaitForAsync(details => details.Sites.All(site => site.Id != "new"));
        Assert.Equal(["marker"], details.Sites.Select(site => site.Id));
    }

    // @spec SITE-031 SITE-033
    [Fact]
    public async Task Watch_RelistsOnExpiryAndDropsVanishedItems()
    {
        var client = new FakeResourceClient { PageSize = 1 };
        client.Set(KubernetesResourceKey.Sites,
            """{"metadata":{"name":"a"},"spec":{"id":"a","name":"A"}}""",
            """{"metadata":{"name":"b"},"spec":{"id":"b","name":"B"}}""");
        await using var catalog = await CatalogHarness.StartAsync(client);
        Assert.Equal(["a", "b"], (await catalog.Provider.GetSiteDetailsAsync()).Sites.Select(site => site.Id));

        var relistStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRelist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siteLists = 0;
        client.BeforeListAsync = (key, _) =>
        {
            if (key == KubernetesResourceKey.Sites && Interlocked.Increment(ref siteLists) == 1)
            {
                relistStarted.TrySetResult();
                return finishRelist.Task;
            }
            return Task.CompletedTask;
        };
        client.Set(KubernetesResourceKey.Sites, """{"metadata":{"name":"b"},"spec":{"id":"b","name":"B"}}""");
        client.Send(KubernetesResourceKey.Sites, WatchEventType.Error, """{"kind":"Status","code":410}""");

        try
        {
            await relistStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await catalog.WaitForStatusAsync(KubernetesCatalogStatus.Unavailable);
            await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(
                async () => await catalog.Provider.GetSiteDetailsAsync());
        }
        finally
        {
            finishRelist.TrySetResult();
        }

        var details = await catalog.WaitForAsync(details => details.Sites.Count() == 1);
        Assert.Equal("b", Assert.Single(details.Sites).Id);
        Assert.Equal(KubernetesCatalogStatus.Available, catalog.Store.Current.Status);
    }

    // @spec SITE-032 SITE-033 SITE-035
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DependencyReferenceChange_HidesOldSnapshotUntilDependencySyncCompletes(bool workloadDependency)
    {
        var oldWorkload = new KubernetesResourceKey(KubernetesResourceKind.Deployment, "site-ns", "old-workload");
        var newWorkload = new KubernetesResourceKey(KubernetesResourceKind.Deployment, "site-ns", "new-workload");
        var oldContent = ConfigMap("site-ns", "old-content");
        var newContent = ConfigMap("site-ns", "new-content");
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, workloadDependency
            ? """{"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home","roles":["old"],"workloadRef":{"kind":"Deployment","name":"old-workload"}}}"""
            : """{"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home","roles":["old"],"contentRef":{"name":"old-content"}}}""");
        client.Set(oldWorkload, """{"metadata":{"name":"old-workload","namespace":"site-ns"},"spec":{"replicas":1}}""");
        client.Set(oldContent, """{"metadata":{"name":"old-content","namespace":"site-ns"},"data":{"old.txt":"old"}}""");
        client.Set(newContent, """{"metadata":{"name":"new-content","namespace":"site-ns"},"data":{"new.txt":"new"}}""");

        var pendingDependency = workloadDependency ? newWorkload : newContent;
        var dependencyListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDependencyList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeListAsync = (key, _) =>
        {
            if (key == pendingDependency)
            {
                dependencyListStarted.TrySetResult();
                return finishDependencyList.Task;
            }
            return Task.CompletedTask;
        };
        await using var catalog = await CatalogHarness.StartAsync(client);

        var original = Assert.Single((await catalog.Provider.GetSiteDetailsAsync()).Sites);
        Assert.Equal(["old"], original.Roles);
        if (!workloadDependency)
        {
            Assert.True(original.Content?.GetFileInfo("old.txt").Exists);
        }

        client.Send(KubernetesResourceKey.Sites, WatchEventType.Modified, workloadDependency
            ? """{"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home","roles":["new"],"workloadRef":{"kind":"Deployment","name":"new-workload"}}}"""
            : """{"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home","roles":["new"],"contentRef":{"name":"new-content"}}}""");

        try
        {
            await dependencyListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await catalog.WaitForStatusAsync(KubernetesCatalogStatus.Synchronizing);
            await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(
                async () => await catalog.Provider.GetSiteDetailsAsync());
        }
        finally
        {
            finishDependencyList.TrySetResult();
        }

        var updated = await catalog.WaitForAsync(_ => true);
        if (workloadDependency)
        {
            Assert.Empty(updated.Sites);
        }
        else
        {
            var site = Assert.Single(updated.Sites);
            Assert.Equal(["new"], site.Roles);
            Assert.True(site.Content?.GetFileInfo("new.txt").Exists);
            Assert.False(site.Content?.GetFileInfo("old.txt").Exists);
        }
    }

    // @spec SITE-033
    [Fact]
    public async Task WatchRetry_PreservesBackoffWhenListingSucceedsButWatchingFails()
    {
        var client = new FakeResourceClient
        {
            WatchFailure = key => key == KubernetesResourceKey.Sites ? new IOException("watch denied") : null
        };
        var attempts = new ConcurrentQueue<DateTimeOffset>();
        client.BeforeListAsync = (key, _) =>
        {
            if (key == KubernetesResourceKey.Sites)
            {
                attempts.Enqueue(DateTimeOffset.UtcNow);
            }
            return Task.CompletedTask;
        };
        await using var catalog = await CatalogHarness.StartAsync(
            client,
            KubernetesCatalogStatus.Unavailable,
            options: new KubernetesCatalogWatcherOptions
            {
                InitialRetryDelay = TimeSpan.FromMilliseconds(80),
                MaxRetryDelay = TimeSpan.FromMilliseconds(500)
            });

        await Eventually(() => attempts.Count >= 3);
        var times = attempts.ToArray();
        var firstDelay = times[1] - times[0];
        var secondDelay = times[2] - times[1];
        Assert.True(secondDelay > firstDelay, $"Expected retry delay to increase; got {firstDelay} then {secondDelay}.");
    }

    // @spec SITE-033 SITE-035
    [Fact]
    public async Task Failures_PublishUnavailableAndRecover()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, """{"metadata":{"name":"a"},"spec":{"id":"a","name":"A"}}""");
        client.ListFailure = key => key.Kind == KubernetesResourceKind.DigitalFortressSite
            ? new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)
            : null;
        await using var catalog = await CatalogHarness.StartAsync(client, KubernetesCatalogStatus.Unavailable);
        await AssertUnavailableAsync<HttpRequestException>(catalog.Provider);

        client.ListFailure = null;
        Assert.Single((await catalog.WaitForAsync(_ => true)).Sites);

        client.Fail(KubernetesResourceKey.Sites, new IOException("connection reset"));
        await catalog.WaitForStatusAsync(KubernetesCatalogStatus.Unavailable);
        Assert.Single((await catalog.WaitForAsync(_ => true)).Sites);
    }

    // @spec SITE-022 SITE-023 SITE-032
    [Fact]
    public async Task LinkedSite_TracksWorkloadAndOnlySubscribesContentWhenAvailable()
    {
        var workload = new KubernetesResourceKey(KubernetesResourceKind.Deployment, "site-ns", "workload");
        var content = ConfigMap("site-ns", "content");
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, """
            {"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home",
            "workloadRef":{"kind":"Deployment","name":"workload"},"contentRef":{"name":"content"}}}
            """);
        client.Set(workload, """{"metadata":{"name":"workload","namespace":"site-ns","uid":"w1"},"spec":{"replicas":0}}""");
        client.Set(content, """{"metadata":{"name":"content","namespace":"site-ns"},"data":{"file.txt":"content"}}""");
        var logger = new TestLogger<KubernetesSiteStatusProvider>();
        await using var catalog = await CatalogHarness.StartAsync(client, statusProvider: new KubernetesSiteStatusProvider(logger));

        Assert.Empty((await catalog.Provider.GetSiteDetailsAsync()).Sites);
        Assert.DoesNotContain(content, client.Lists);

        client.Send(workload, WatchEventType.Modified,
            """{"metadata":{"name":"workload","namespace":"site-ns","uid":"w1"},"spec":{"replicas":1},"status":{"readyReplicas":0}}""");
        var site = Assert.Single((await catalog.WaitForAsync(details => details.Sites.Any())).Sites);
        Assert.True(site.Content?.GetFileInfo("file.txt").Exists);

        client.Send(content, WatchEventType.Modified,
            """{"metadata":{"name":"content","namespace":"site-ns"},"data":{"changed.txt":"content"}}""");
        await catalog.WaitForAsync(details =>
            details.Sites.SingleOrDefault()?.Content?.GetFileInfo("changed.txt").Exists == true);

        client.Send(workload, WatchEventType.Deleted, """{"metadata":{"name":"workload","namespace":"site-ns","uid":"w1"}}""");
        await catalog.WaitForAsync(details => !details.Sites.Any());
        Assert.Contains(logger.Warnings, warning =>
            warning.Contains("home") && warning.Contains("site-ns") && warning.Contains("Deployment") && warning.Contains("workload"));
        await Eventually(() => !client.IsWatching(content));

        client.Send(workload, WatchEventType.Added,
            """{"metadata":{"name":"workload","namespace":"site-ns","uid":"w2"},"spec":{}}""");
        await catalog.WaitForAsync(details => details.Sites.Any());

        client.Send(KubernetesResourceKey.Sites, WatchEventType.Deleted, """{"metadata":{"name":"home","namespace":"site-ns"}}""");
        await catalog.WaitForAsync(details => !details.Sites.Any());
        await Eventually(() => !client.IsWatching(workload) && !client.IsWatching(content));
    }

    // @spec SITE-024 SITE-032
    [Fact]
    public async Task LinkedSite_RejectsNamespaceOverrideWithoutWorkloadSubscription()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, """
            {"metadata":{"name":"home","namespace":"site-ns"},"spec":{"id":"home","name":"Home",
            "workloadRef":{"kind":"Deployment","name":"workload","namespace":"other-ns"}}}
            """);
        await using var catalog = await CatalogHarness.StartAsync(client, KubernetesCatalogStatus.Unavailable);

        await AssertUnavailableAsync<InvalidDataException>(catalog.Provider);
        Assert.Equal([KubernetesResourceKey.Sites], client.Lists.Distinct());
    }

    // @spec SITE-026
    [Fact]
    public async Task Watcher_UsesInjectedSiteStatusProvider()
    {
        var client = new FakeResourceClient();
        client.Set(KubernetesResourceKey.Sites, """{"metadata":{"name":"home"},"spec":{"id":"home","name":"Home"}}""");
        var statusProvider = new StubSiteStatusProvider();
        await using var catalog = await CatalogHarness.StartAsync(client, statusProvider: statusProvider);

        Assert.Empty((await catalog.Provider.GetSiteDetailsAsync()).Sites);
        Assert.Equal("home", statusProvider.LastResource?.Spec?.Id);

        statusProvider.Status = SiteStatus.Available;
        client.Send(KubernetesResourceKey.Sites, WatchEventType.Modified, """{"metadata":{"name":"home"},"spec":{"id":"home","name":"Home"}}""");
        await catalog.WaitForAsync(details => details.Sites.Any());

        statusProvider.Error = new InvalidOperationException("status failed");
        client.Send(KubernetesResourceKey.Sites, WatchEventType.Modified, """{"metadata":{"name":"home"},"spec":{"id":"home","name":"Home 2"}}""");
        await catalog.WaitForStatusAsync(KubernetesCatalogStatus.Unavailable);
        Assert.Same(statusProvider.Error, await AssertUnavailableAsync<InvalidOperationException>(catalog.Provider));
    }

    // @spec SITE-021 SITE-022
    [Theory]
    [InlineData("Deployment", 0, SiteStatus.Unavailable)]
    [InlineData("Deployment", 1, SiteStatus.Available)]
    [InlineData("StatefulSet", 0, SiteStatus.Unavailable)]
    [InlineData("StatefulSet", 2, SiteStatus.Available)]
    [InlineData("ReplicaSet", 0, SiteStatus.Unavailable)]
    [InlineData("ReplicaSet", 3, SiteStatus.Available)]
    [InlineData("Deployment", null, SiteStatus.Available)]
    public async Task SiteStatus_UsesDesiredReplicas(string kind, int? replicas, SiteStatus expected)
    {
        var statusProvider = new KubernetesSiteStatusProvider();
        var resource = CreateLinkedResource(kind, replicas is null
            ? """{"spec":{},"status":{"readyReplicas":0}}"""
            : $$$"""{"spec":{"replicas":{{{replicas}}}},"status":{"readyReplicas":99}}""");

        Assert.Equal(expected, await statusProvider.GetSiteStatusAsync(resource));
        Assert.Equal(SiteStatus.Available, await statusProvider.GetSiteStatusAsync(
            new KubernetesDigitalFortressSiteResource { Spec = new() { Id = "unlinked", Name = "Unlinked" } }));
    }

    // @spec SITE-023 SITE-024
    [Fact]
    public async Task SiteStatus_TreatsMissingWorkloadAsUnavailableAndRequiresSynchronization()
    {
        var logger = new TestLogger<KubernetesSiteStatusProvider>();
        var statusProvider = new KubernetesSiteStatusProvider(logger);

        Assert.Equal(SiteStatus.Unavailable, await statusProvider.GetSiteStatusAsync(CreateLinkedResource("StatefulSet", null)));
        Assert.Contains(logger.Warnings, warning =>
            warning.Contains("home") && warning.Contains("site-ns") &&
            warning.Contains("StatefulSet") && warning.Contains("workload"));

        var linked = CreateLinkedResource("StatefulSet", null);
        var unsynchronized = new KubernetesDigitalFortressSiteResource { Metadata = linked.Metadata, Spec = linked.Spec };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await statusProvider.GetSiteStatusAsync(unsynchronized));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await statusProvider.GetSiteStatusAsync(CreateLinkedResource("StatefulSet", "{}"), cancellation.Token));
    }

    // @spec SITE-024
    [Theory]
    [InlineData("Job", "workload", "site-ns")]
    [InlineData("deployment", "workload", "site-ns")]
    [InlineData("Deployment", "", "site-ns")]
    [InlineData("Deployment", "../workload", "site-ns")]
    [InlineData("Deployment", "Workload", "site-ns")]
    [InlineData("Deployment", "workload\n", "site-ns")]
    [InlineData("Deployment", "workload", null)]
    [InlineData("Deployment", "workload", " ")]
    public async Task SiteStatus_RejectsInvalidReferences(string kind, string name, string? resourceNamespace)
    {
        var resource = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = resourceNamespace },
            Spec = new() { Id = "home", Name = "Home", WorkloadRef = new() { Kind = kind, Name = name } },
            Workload = new(null)
        };

        Assert.Throws<InvalidDataException>(() => KubernetesSiteStatusProvider.GetWorkloadKey(resource));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new KubernetesSiteStatusProvider().GetSiteStatusAsync(resource));
    }

    // @spec SITE-024
    [Theory]
    [InlineData(253, true)]
    [InlineData(254, false)]
    public void SiteStatus_ValidatesWorkloadNameLength(int length, bool valid)
    {
        var resource = new KubernetesDigitalFortressSiteResource
        {
            Metadata = new() { NamespaceProperty = "site-ns" },
            Spec = new() { Id = "home", Name = "Home", WorkloadRef = new() { Kind = "Deployment", Name = new string('a', length) } }
        };
        if (valid)
        {
            Assert.Equal(new string('a', length), KubernetesSiteStatusProvider.GetWorkloadKey(resource).Name);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => KubernetesSiteStatusProvider.GetWorkloadKey(resource));
        }
    }

    // @spec SITE-024
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"spec":{"replicas":-1}}""")]
    [InlineData("""{"spec":{"replicas":"invalid"}}""")]
    public async Task SiteStatus_RejectsMalformedWorkload(string workload)
    {
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new KubernetesSiteStatusProvider().GetSiteStatusAsync(CreateLinkedResource("ReplicaSet", workload)));
    }

    // @spec SITE-034
    [Fact]
    public void Store_SwapsStateBeforeSignalingAndLogsSubscriberErrors()
    {
        var logger = new TestLogger<KubernetesCatalogSnapshotStore>();
        var store = new KubernetesCatalogSnapshotStore(logger);
        var token = store.GetChangeToken();
        var published = new KubernetesCatalogState(KubernetesCatalogStatus.Available, new DigitalFortressDetails("x"));
        KubernetesCatalogState? observed = null;
        IChangeToken? observedToken = null;
        token.RegisterChangeCallback(_ => throw new InvalidOperationException("subscriber failed"), null);
        token.RegisterChangeCallback(_ => { observed = store.Current; observedToken = store.GetChangeToken(); }, null);

        store.Publish(published);

        Assert.Same(published, observed);
        Assert.NotSame(token, observedToken);
        Assert.False(observedToken!.HasChanged);
        Assert.Contains(logger.Errors, error => error.Contains("subscriber"));
    }

    // @spec SITE-031 SITE-032
    [Fact]
    public async Task ResourceClient_ListsWithPagingAndNameSelectors()
    {
        var handler = new KubernetesHandler();
        handler.Responses.Enqueue("""{"metadata":{"resourceVersion":"5","continue":"next"},"items":[{"metadata":{"name":"a"}}]}""");
        handler.Responses.Enqueue("""{"metadata":{"resourceVersion":"6"},"items":[{"metadata":{"name":"cm"},"binaryData":{"a":"AQID"}}]}""");
        handler.Responses.Enqueue("""{"metadata":{"resourceVersion":"7"},"items":[]}""");
        using var kubernetes = CreateClient(handler);
        var client = new KubernetesResourceClient(kubernetes);

        var page = await client.ListAsync(KubernetesResourceKey.Sites, "token", default);
        Assert.Equal("5", page.ResourceVersion);
        Assert.Equal("next", page.ContinueToken);
        Assert.Single(page.Items);
        var configMap = await client.ListAsync(ConfigMap("ns", "cm"), null, default);
        Assert.Equal("AQID", configMap.Items[0].GetProperty("binaryData").GetProperty("a").GetString());
        Assert.Null(configMap.ContinueToken);
        await client.ListAsync(new KubernetesResourceKey(KubernetesResourceKind.StatefulSet, "ns", "db"), null, default);

        Assert.Equal("/apis/digitalfortress.swick.app/v1alpha1/digitalfortresssites", handler.Requests[0].AbsolutePath);
        Assert.Contains("continue=token", handler.Requests[0].Query);
        Assert.Contains("limit=500", handler.Requests[0].Query);
        Assert.Equal("/api/v1/namespaces/ns/configmaps", handler.Requests[1].AbsolutePath);
        Assert.Contains("fieldSelector=metadata.name%3Dcm", handler.Requests[1].Query);
        Assert.Equal("/apis/apps/v1/namespaces/ns/statefulsets", handler.Requests[2].AbsolutePath);
        Assert.Contains("fieldSelector=metadata.name%3Ddb", handler.Requests[2].Query);
    }

    // @spec SITE-031 SITE-033
    [Fact]
    public async Task ResourceClient_RetriesClientInitializationAfterFailure()
    {
        var handler = new KubernetesHandler();
        handler.Responses.Enqueue("""{"metadata":{"resourceVersion":"5"},"items":[]}""");
        using var kubernetes = CreateClient(handler);
        var factoryCalls = 0;
        var client = new KubernetesResourceClient(() =>
        {
            if (Interlocked.Increment(ref factoryCalls) == 1)
            {
                throw new InvalidOperationException("Configuration is temporarily unavailable.");
            }

            return kubernetes;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ListAsync(KubernetesResourceKey.Sites, null, default));
        var page = await client.ListAsync(KubernetesResourceKey.Sites, null, default);

        Assert.Empty(page.Items);
        Assert.Equal(2, factoryCalls);
    }

    // @spec SITE-031
    [Fact]
    public async Task ResourceClient_StreamsWatchEventsAndReportsExpiry()
    {
        var handler = new KubernetesHandler();
        handler.Responses.Enqueue(
            "{\"type\":\"ADDED\",\"object\":{\"metadata\":{\"name\":\"a\",\"resourceVersion\":\"8\"}}}\n" +
            "{\"type\":\"BOOKMARK\",\"object\":{\"metadata\":{\"resourceVersion\":\"9\"}}}\n");
        using var kubernetes = CreateClient(handler);
        var client = new KubernetesResourceClient(kubernetes);
        var key = new KubernetesResourceKey(KubernetesResourceKind.Deployment, "ns", "web");

        var events = new List<KubernetesResourceEvent>();
        await foreach (var change in client.WatchAsync(key, "7", 30, default))
        {
            events.Add(change);
        }

        Assert.Equal([WatchEventType.Added, WatchEventType.Bookmark], events.Select(change => change.Type));
        var query = handler.Requests[0].Query;
        Assert.Equal("/apis/apps/v1/namespaces/ns/deployments", handler.Requests[0].AbsolutePath);
        Assert.Contains("watch=true", query);
        Assert.Contains("resourceVersion=7", query);
        Assert.Contains("allowWatchBookmarks=true", query);
        Assert.Contains("fieldSelector=metadata.name%3Dweb", query);

        handler.Status = HttpStatusCode.Gone;
        await Assert.ThrowsAsync<KubernetesResourceExpiredException>(async () =>
        {
            await foreach (var _ in client.WatchAsync(key, "7", 30, default))
            {
            }
        });
    }

    private static async Task<TInner> AssertUnavailableAsync<TInner>(IDigitalFortressProvider provider) where TInner : Exception
    {
        var error = await Assert.ThrowsAsync<DigitalFortressCatalogUnavailableException>(async () => await provider.GetSiteDetailsAsync());
        return Assert.IsType<TInner>(error.InnerException);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private static KubernetesResourceKey ConfigMap(string resourceNamespace, string name) =>
        new(KubernetesResourceKind.ConfigMap, resourceNamespace, name);

    private static Kubernetes CreateClient(KubernetesHandler handler) =>
        new(new KubernetesClientConfiguration { Host = "http://localhost" }, handler);

    private static KubernetesDigitalFortressSiteResource CreateLinkedResource(string kind, string? workload) => new()
    {
        Metadata = new() { NamespaceProperty = "site-ns" },
        Spec = new() { Id = "home", Name = "Home", WorkloadRef = new() { Kind = kind, Name = "workload" } },
        Workload = new(workload is null ? null : JsonDocument.Parse(workload).RootElement.Clone())
    };

    internal sealed class CatalogHarness : IAsyncDisposable
    {
        private readonly KubernetesCatalogWatcher _watcher;

        private CatalogHarness(KubernetesCatalogWatcher watcher, KubernetesCatalogSnapshotStore store)
        {
            _watcher = watcher;
            Store = store;
            Provider = new KubernetesDigitalFortressProvider(store);
        }

        public KubernetesCatalogSnapshotStore Store { get; }
        public KubernetesDigitalFortressProvider Provider { get; }

        public static async Task<CatalogHarness> StartAsync(
            IKubernetesResourceClient client,
            KubernetesCatalogStatus expected = KubernetesCatalogStatus.Available,
            ISiteStatusProvider<KubernetesDigitalFortressSiteResource>? statusProvider = null,
            ILogger<KubernetesCatalogWatcher>? logger = null,
            KubernetesCatalogWatcherOptions? options = null)
        {
            var store = new KubernetesCatalogSnapshotStore();
            var watcher = new KubernetesCatalogWatcher(
                store, client, statusProvider, logger, options ?? new KubernetesCatalogWatcherOptions
                {
                    InitialRetryDelay = TimeSpan.FromMilliseconds(20),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(100)
                });
            var harness = new CatalogHarness(watcher, store);
            await watcher.StartAsync(default);
            await harness.WaitForStatusAsync(expected);
            return harness;
        }

        public async Task<KubernetesCatalogState> WaitForStatusAsync(KubernetesCatalogStatus status) =>
            await WaitAsync(state => state.Status == status);

        public async Task<DigitalFortressDetails> WaitForAsync(Func<DigitalFortressDetails, bool> predicate) =>
            (await WaitAsync(state =>
                state is { Status: KubernetesCatalogStatus.Available, Details: { } details } && predicate(details))).Details!;

        private async Task<KubernetesCatalogState> WaitAsync(Func<KubernetesCatalogState, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var token = Store.GetChangeToken();
                var state = Store.Current;
                if (predicate(state))
                {
                    return state;
                }

                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.RegisterChangeCallback(_ => changed.TrySetResult(), null);
                await changed.Task.WaitAsync(timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _watcher.StopAsync(default);
            _watcher.Dispose();
        }
    }

    internal sealed class FakeResourceClient : IKubernetesResourceClient
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<KubernetesResourceKey, JsonElement[]> _items = [];
        private readonly Dictionary<KubernetesResourceKey, Channel<object>> _watches = [];
        private readonly Dictionary<KubernetesResourceKey, int> _active = [];
        private readonly List<KubernetesResourceKey> _lists = [];

        public int PageSize { get; init; } = int.MaxValue;
        public Func<KubernetesResourceKey, Exception?>? ListFailure { get; set; }
        public Func<KubernetesResourceKey, Exception?>? WatchFailure { get; set; }
        public Func<KubernetesResourceKey, CancellationToken, Task>? BeforeListAsync { get; set; }

        public IReadOnlyList<KubernetesResourceKey> Lists
        {
            get
            {
                lock (_lock)
                {
                    return [.. _lists];
                }
            }
        }

        public void Set(KubernetesResourceKey key, params string[] items)
        {
            lock (_lock)
            {
                _items[key] = [.. items.Select(item => JsonDocument.Parse(item).RootElement.Clone())];
            }
        }

        public void Send(KubernetesResourceKey key, WatchEventType type, string item) =>
            Watch(key).Writer.TryWrite(new KubernetesResourceEvent(type, JsonDocument.Parse(item).RootElement.Clone()));

        public void Fail(KubernetesResourceKey key, Exception exception) => Watch(key).Writer.TryWrite(exception);

        public bool IsWatching(KubernetesResourceKey key)
        {
            lock (_lock)
            {
                return _active.GetValueOrDefault(key) > 0;
            }
        }

        public async Task<KubernetesResourcePage> ListAsync(
            KubernetesResourceKey key, string? continueToken, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _lists.Add(key);
            }
            if (BeforeListAsync is { } beforeList)
            {
                await beforeList(key, cancellationToken);
            }

            lock (_lock)
            {
                if (ListFailure?.Invoke(key) is { } failure)
                {
                    throw failure;
                }
                var items = _items.GetValueOrDefault(key) ?? [];
                var offset = continueToken is null ? 0 : int.Parse(continueToken);
                var page = items.Skip(offset).Take(PageSize).ToArray();
                var next = offset + page.Length < items.Length ? (offset + page.Length).ToString() : null;
                return new KubernetesResourcePage(page, "1", next);
            }
        }

        public async IAsyncEnumerable<KubernetesResourceEvent> WatchAsync(
            KubernetesResourceKey key, string resourceVersion, int timeoutSeconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (WatchFailure?.Invoke(key) is { } failure)
            {
                throw failure;
            }
            var channel = Watch(key);
            lock (_lock)
            {
                _active[key] = _active.GetValueOrDefault(key) + 1;
            }
            try
            {
                while (true)
                {
                    var item = await channel.Reader.ReadAsync(cancellationToken);
                    if (item is Exception exception)
                    {
                        throw exception;
                    }
                    yield return (KubernetesResourceEvent)item;
                }
            }
            finally
            {
                lock (_lock)
                {
                    _active[key]--;
                }
            }
        }

        private Channel<object> Watch(KubernetesResourceKey key)
        {
            lock (_lock)
            {
                if (!_watches.TryGetValue(key, out var channel))
                {
                    channel = Channel.CreateUnbounded<object>();
                    _watches.Add(key, channel);
                }
                return channel;
            }
        }
    }

    private sealed class StubSiteStatusProvider : ISiteStatusProvider<KubernetesDigitalFortressSiteResource>
    {
        public SiteStatus Status { get; set; } = SiteStatus.Unavailable;
        public Exception? Error { get; set; }
        public KubernetesDigitalFortressSiteResource? LastResource { get; private set; }

        public ValueTask<SiteStatus> GetSiteStatusAsync(
            KubernetesDigitalFortressSiteResource site, CancellationToken cancellationToken = default)
        {
            LastResource = site;
            return Error is null ? ValueTask.FromResult(Status) : ValueTask.FromException<SiteStatus>(Error);
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Warnings)
            {
                if (logLevel >= LogLevel.Error)
                {
                    Errors.Add(formatter(state, exception));
                }
                if (logLevel >= LogLevel.Warning)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class KubernetesHandler : DelegatingHandler
    {
        public Queue<string> Responses { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                RequestMessage = request,
                Content = new StringContent(Responses.TryDequeue(out var body) ? body : "{}", Encoding.UTF8, "application/json")
            });
        }
    }
}
