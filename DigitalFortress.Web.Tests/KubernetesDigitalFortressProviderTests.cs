using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using Microsoft.Extensions.Logging;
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

    // @spec SITE-005 SITE-007 SITE-027
    [Fact]
    public async Task GetSiteDetails_ReadsCamelCaseResourcesAndConfigMapContent()
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[{"metadata":{"name":"home","namespace":"test-ns"},"spec":{"id":"home","name":"Home","roles":["ops"],
                "isPrivate":true,"usageInstructions":"Hello","apps":[{"name":"App","store":"google","storeId":"app"}],
                "contentRef":{"name":"home-content","key":"logo.png"}}}]}
                """,
            ConfigMap = """{"metadata":{"name":"home-content"},"data":{"other.txt":"hidden"},"binaryData":{"logo.png":"AQID"}}"""
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var details = await provider.GetSiteDetailsAsync();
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
        Assert.Contains("/apis/digitalfortress.swick.app/v1alpha1/digitalfortresssites", handler.Paths);
        Assert.Contains("/api/v1/namespaces/test-ns/configmaps/home-content", handler.Paths);
    }

    // @spec SITE-005 SITE-007
    [Fact]
    public async Task GetSiteAsync_OnlyFetchesContentForRequestedSite()
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[
                  {"metadata":{"namespace":"first-ns"},"spec":{"id":"first","name":"First","contentRef":{"name":"first-content"}}},
                  {"metadata":{"namespace":"requested-ns"},"spec":{"id":"requested","name":"Requested","contentRef":{"name":"requested-content"}}}
                ]}
                """,
            ConfigMap = """{"data":{"file.txt":"content"}}"""
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var site = await provider.GetSiteAsync("requested");

        Assert.Equal("requested", site?.Id);
        Assert.Equal(
            ["/apis/digitalfortress.swick.app/v1alpha1/digitalfortresssites",
             "/api/v1/namespaces/requested-ns/configmaps/requested-content"],
            handler.Paths);
    }

    // @spec SITE-005 SITE-007
    [Fact]
    public async Task GetSiteDetails_ReadsContentInEachResourceNamespace()
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[
                  {"metadata":{"namespace":"first-ns"},"spec":{"id":"first","name":"First","contentRef":{"name":"content"}}},
                  {"metadata":{"namespace":"second-ns"},"spec":{"id":"second","name":"Second","contentRef":{"name":"content"}}}
                ]}
                """,
            ConfigMap = """{"data":{"file.txt":"content"}}"""
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var sites = (await provider.GetSiteDetailsAsync()).Sites.ToArray();

        Assert.Equal(["first", "second"], sites.Select(site => site.Id));
        Assert.All(sites, site => Assert.True(site.Content?.GetFileInfo("file.txt").Exists));
        Assert.Equal(
            ["/apis/digitalfortress.swick.app/v1alpha1/digitalfortresssites",
             "/api/v1/namespaces/first-ns/configmaps/content",
             "/api/v1/namespaces/second-ns/configmaps/content"],
            handler.Paths);
    }

    // @spec SITE-007
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, " ")]
    [InlineData(true, " ")]
    public async Task ContentReference_RejectsMissingNamespace(bool lookup, string? resourceNamespace)
    {
        var handler = new KubernetesHandler
        {
            Sites = System.Text.Json.JsonSerializer.Serialize(new
            {
                items = new[]
                {
                    new
                    {
                        metadata = new { @namespace = resourceNamespace },
                        spec = new { id = "home", name = "Home", contentRef = new { name = "content" } }
                    }
                }
            })
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            if (lookup)
                await provider.GetSiteAsync("home");
            else
                await provider.GetSiteDetailsAsync();
        });

        Assert.Contains("namespace", error.Message);
        Assert.Single(handler.Paths);
    }

    // @spec SITE-020
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossNamespaceDuplicates_AreRejected(bool lookup)
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[
                  {"metadata":{"namespace":"first-ns"},"spec":{"id":"home","name":"First"}},
                  {"metadata":{"namespace":"second-ns"},"spec":{"id":"home","name":"Second"}}
                ]}
                """
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            if (lookup)
                await provider.GetSiteAsync("HOME");
            else
                await provider.GetSiteDetailsAsync();
        });
        Assert.Contains("Duplicate DigitalFortressSite id", error.Message);
    }

    [Fact]
    public async Task GetSiteDetails_LogsAndIgnoresUnknownAppStore()
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[
                  {"spec":{"id":"legacy","name":"Legacy","apps":[{"name":"App","store":"android","storeId":"app"}]}},
                  {"spec":{"id":"valid","name":"Valid"}}
                ]}
                """
        };
        var logger = new TestLogger<KubernetesDigitalFortressProvider>();
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client, logger: logger);

        var sites = (await provider.GetSiteDetailsAsync()).Sites.ToArray();

        Assert.Equal(2, sites.Length);
        Assert.Equal(AppStore.None, Assert.Single(sites[0].Apps).Store);
        Assert.Contains(logger.Warnings, warning => warning.Contains("android") && warning.Contains("legacy"));
    }

    [Fact]
    public async Task GetSiteDetails_ReflectsChangesAndPropagatesFailures()
    {
        var handler = new KubernetesHandler { Sites = """{"items":[]}""" };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);
        Assert.Empty((await provider.GetSiteDetailsAsync()).Sites);

        handler.Sites = """{"items":[{"spec":{"id":"new","name":"New","roles":["admin"]}}]}""";
        Assert.Equal(["admin"], Assert.Single((await provider.GetSiteDetailsAsync()).Sites).Roles);

        handler.Sites = """{"items":[{"spec":{"id":"new","name":"New"}},{"spec":{"id":"new","name":"Duplicate"}}]}""";
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.GetSiteDetailsAsync());
        handler.Status = HttpStatusCode.Forbidden;
        await Assert.ThrowsAnyAsync<Exception>(async () => await provider.GetSiteDetailsAsync());
    }

    private static Kubernetes CreateClient(KubernetesHandler handler) =>
        new(new KubernetesClientConfiguration { Host = "http://localhost" }, handler);

    // @spec SITE-021
    [Fact]
    public async Task SiteStatus_UnselectedSiteDoesNotReadPods()
    {
        var handler = new KubernetesHandler();
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);
        Assert.Equal(SiteStatus.Available, await statusProvider.GetSiteStatusAsync(
            new KubernetesDigitalFortressSiteResource { Spec = new() { Id = "home", Name = "Home" } }));
        Assert.Empty(handler.Paths);
    }

    // @spec SITE-022
    [Theory]
    [InlineData("""{"items":[]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Running"}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"False"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"Unknown"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Pending","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Succeeded","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Failed","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"metadata":{"deletionTimestamp":"2026-11-30T12:00:00Z"},"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Running","conditions":[{"type":"ContainersReady","status":"True"}]}}]}""", SiteStatus.Unavailable)]
    [InlineData("""{"items":[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Available)]
    [InlineData("""{"items":[{},{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]}""", SiteStatus.Available)]
    public async Task SiteStatus_RequiresRunningReadyNonTerminatingPod(string pods, SiteStatus expected)
    {
        var handler = new KubernetesHandler { Pods = pods };
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);
        var resource = CreateSelectedResource();

        Assert.Equal(expected, await statusProvider.GetSiteStatusAsync(resource));
        Assert.Equal(["/api/v1/namespaces/site-ns/pods"], handler.Paths);
        Assert.Contains("labelSelector=app%3Dhome%2Cexample.com%2Ftier%3Dweb", handler.Queries.Single());
        Assert.DoesNotContain("watch=true", handler.Queries.Single());
    }

    // @spec SITE-022 SITE-023 SITE-025
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedSite_RetainsOfflineSitesAndContentAndRefreshesStatus(bool lookup)
    {
        var handler = new KubernetesHandler
        {
            Sites = """
                {"items":[{"metadata":{"namespace":"site-ns"},"spec":{"id":"home","name":"Home",
                "podSelector":{"matchLabels":{"app":"home"}},"contentRef":{"name":"content"}}}]}
                """,
            Pods = """{"items":[]}""",
            ConfigMap = """{"data":{"file.txt":"content"}}"""
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);
        async Task<SiteInfo?> LoadAsync() => lookup
            ? await provider.GetSiteAsync("home")
            : (await provider.GetSiteDetailsAsync()).Sites.SingleOrDefault();

        var offline = Assert.IsType<SiteInfo>(await LoadAsync());
        Assert.False(offline.IsAvailable);
        Assert.True(offline.Content?.GetFileInfo("file.txt").Exists);
        Assert.False(Assert.Single(ClientManifest.Create(await provider.GetSiteDetailsAsync(), new()).Sites).IsAvailable);
        handler.Pods = ReadyPods;
        Assert.True((await LoadAsync())?.IsAvailable);
        Assert.True(Assert.Single(ClientManifest.Create(await provider.GetSiteDetailsAsync(), new()).Sites).IsAvailable);

        handler.Paths.Clear();
        handler.Pods = """{"items":[]}""";
        Assert.False((await LoadAsync())?.IsAvailable);
        Assert.Contains(handler.Paths, path => path.Contains("/configmaps/"));

        handler.Sites = """
            {"items":[
            {"metadata":{"namespace":"site-ns"},"spec":{"id":"home","name":"Home",
            "podSelector":{"matchLabels":{"app":"home"}}}},
            {"metadata":{"namespace":"other-ns"},"spec":{"id":"home","name":"Duplicate"}}]}
            """;
        await Assert.ThrowsAsync<InvalidDataException>(async () => await LoadAsync());
    }

    // @spec SITE-024
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task SiteStatus_PropagatesPodErrorsAndCancellation(HttpStatusCode status)
    {
        var handler = new KubernetesHandler { PodStatus = status };
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);
        var resource = CreateSelectedResource();

        await Assert.ThrowsAnyAsync<Exception>(async () => await statusProvider.GetSiteStatusAsync(resource));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await statusProvider.GetSiteStatusAsync(resource, cancellation.Token));
    }

    // @spec SITE-024
    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"matchLabels":{}}""")]
    [InlineData("""{"matchLabels":{"":"value"}}""")]
    [InlineData("""{"matchLabels":{"app":"bad,value"}}""")]
    [InlineData("""{"matchLabels":{"app":null}}""")]
    [InlineData("""{"matchLabels":{"app":"bad\n"}}""")]
    [InlineData("""{"matchLabels":{"UPPER.example/app":"home"}}""")]
    [InlineData("""{"matchLabels":{"example.com/":"home"}}""")]
    [InlineData("""{"matchLabels":{"a/b/c":"home"}}""")]
    [InlineData("""{"matchLabels":{"app":"home"},"namespace":"other"}""")]
    [InlineData("""{"matchLabels":{"app":"home"},"matchExpressions":[]}""")]
    public async Task SiteStatus_RejectsInvalidSelectorsWithoutPodRead(string selector)
    {
        var handler = new KubernetesHandler();
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);
        var resource = CreateSelectedResource(selector);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await statusProvider.GetSiteStatusAsync(resource));
        Assert.Empty(handler.Paths);
    }

    // @spec SITE-024
    [Theory]
    [InlineData(63, 63, 253, true)]
    [InlineData(64, 1, 253, false)]
    [InlineData(1, 64, 253, false)]
    [InlineData(1, 1, 254, false)]
    [InlineData(1, 0, 1, true)]
    public async Task SiteStatus_ValidatesLabelLengths(int nameLength, int valueLength, int prefixLength, bool valid)
    {
        var handler = new KubernetesHandler();
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);
        var prefix = prefixLength == 1 ? "a" :
            string.Join(".", Enumerable.Repeat(new string('a', 63), 3)) + "." + new string('a', prefixLength - 192);
        var selector = JsonSerializer.Serialize(new
        {
            matchLabels = new Dictionary<string, string>
            {
                [$"{prefix}/{new string('A', nameLength)}"] = new('v', valueLength)
            }
        });
        var resource = CreateSelectedResource(selector);
        if (valid)
        {
            Assert.Equal(SiteStatus.Available, await statusProvider.GetSiteStatusAsync(resource));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await statusProvider.GetSiteStatusAsync(resource));
            Assert.Empty(handler.Paths);
        }
    }

    // @spec SITE-024
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":"invalid"}""")]
    public async Task SiteStatus_RejectsMalformedPodList(string pods)
    {
        var handler = new KubernetesHandler { Pods = pods };
        using var client = CreateClient(handler);
        var statusProvider = new KubernetesSiteStatusProvider(client);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await statusProvider.GetSiteStatusAsync(CreateSelectedResource()));
    }

    // @spec SITE-024
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task SiteStatus_RejectsMissingNamespace(string? resourceNamespace)
    {
        var handler = new KubernetesHandler();
        using var client = CreateClient(handler);
        var resource = CreateSelectedResource(resourceNamespace: resourceNamespace);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new KubernetesSiteStatusProvider(client).GetSiteStatusAsync(resource));
        Assert.Empty(handler.Paths);
    }

    // @spec SITE-024
    [Theory]
    [InlineData("""{"kind":"Deployment","name":"old"}""")]
    [InlineData("null")]
    public async Task SelectedSite_RejectsLegacyWorkloadRef(string reference)
    {
        var handler = new KubernetesHandler
        {
            Sites = $$$"""
                {"items":[{"metadata":{"namespace":"site-ns"},"spec":{"id":"home","name":"Home",
                "workloadRef":{{{reference}}}}}]}
                """
        };
        using var client = CreateClient(handler);
        var provider = new KubernetesDigitalFortressProvider(client);

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.GetSiteDetailsAsync());
        Assert.Contains("podSelector", error.Message);
        Assert.Single(handler.Paths);
    }

    // @spec SITE-022
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SiteStatus_FollowsContinuationUntilReadyOrExhausted(bool readyOnSecondPage)
    {
        var handler = new KubernetesHandler
        {
            Pods = """{"metadata":{"continue":"next/page+="},"items":[]}""",
            NextPods = readyOnSecondPage ? ReadyPods : """{"items":[]}"""
        };
        using var client = CreateClient(handler);
        Assert.Equal(readyOnSecondPage ? SiteStatus.Available : SiteStatus.Unavailable,
            await new KubernetesSiteStatusProvider(client).GetSiteStatusAsync(CreateSelectedResource()));
        Assert.Equal(2, handler.Paths.Count);
        Assert.Contains("continue=next%2Fpage%2B%3D", handler.Queries[1]);
        Assert.Contains("labelSelector=app%3Dhome%2Cexample.com%2Ftier%3Dweb", handler.Queries[1]);
    }

    // @spec SITE-026
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_UsesInjectedSiteStatusProvider(bool lookup)
    {
        var handler = new KubernetesHandler
        {
            Sites = """{"items":[{"spec":{"id":"home","name":"Home"}}]}"""
        };
        using var client = CreateClient(handler);
        var statusProvider = new StubSiteStatusProvider();
        var provider = new KubernetesDigitalFortressProvider(client, siteStatusProvider: statusProvider);
        async Task<SiteInfo?> LoadAsync() => lookup
            ? await provider.GetSiteAsync("home")
            : (await provider.GetSiteDetailsAsync()).Sites.SingleOrDefault();

        Assert.False((await LoadAsync())?.IsAvailable);
        Assert.Equal("home", statusProvider.LastResource?.Spec?.Id);
        statusProvider.Status = SiteStatus.Available;
        Assert.True((await LoadAsync())?.IsAvailable);
        statusProvider.Error = new InvalidOperationException("status failed");
        Assert.Same(statusProvider.Error,
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await LoadAsync()));
    }

    private const string ReadyPods = """{"items":[{"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}]}""";

    private static KubernetesDigitalFortressSiteResource CreateSelectedResource(
        string selector = """{"matchLabels":{"app":"home","example.com/tier":"web"}}""",
        string? resourceNamespace = "site-ns") =>
        JsonSerializer.Deserialize<KubernetesDigitalFortressSiteResource>($$$"""
        {
            "metadata": {"namespace": {{{JsonSerializer.Serialize(resourceNamespace)}}}},
            "spec": {"id":"home","name":"Home","podSelector":{{{selector}}}}
        }
        """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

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

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class KubernetesHandler : DelegatingHandler
    {
        public string Sites { get; set; } = """{"items":[]}""";
        public string ConfigMap { get; set; } = "{}";
        public string Pods { get; set; } = ReadyPods;
        public string? NextPods { get; set; }
        public HttpStatusCode PodStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string> Paths { get; } = [];
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            Queries.Add(request.RequestUri.Query);
            var isPodList = path.EndsWith("/pods", StringComparison.Ordinal);
            var pods = request.RequestUri.Query.Contains("continue=") ? NextPods ?? Pods : Pods;
            return Task.FromResult(new HttpResponseMessage(isPodList ? PodStatus : Status)
            {
                RequestMessage = request,
                Content = new StringContent(isPodList ? pods :
                    path.Contains("/configmaps/") ? ConfigMap : Sites, Encoding.UTF8, "application/json")
            });
        }
    }
}
