using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using System.Text;
using DigitalFortress.Kubernetes;
using DigitalFortress.Web.Services;
using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class KubernetesUserProfileProviderTests
{
    private static readonly UserProfileStoreOptions Options = new()
    {
        InstanceId = "stable-instance",
        Namespace = "profiles"
    };

    // @spec SITE-042
    [Fact]
    public async Task GetDoesNotCreateMissingProfileAndUsesOpaqueIdentityKey()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);

        Assert.Null(await provider.GetAsync(new("https://identity.example", "alice")));
        Assert.Null(await provider.GetAsync(new("https://identity.example", "bob")));

        Assert.Empty(client.CreatedNames);
        Assert.Equal(2, client.ReadNames.Distinct().Count());
        Assert.All(client.ReadNames, name =>
        {
            Assert.StartsWith("profile-", name);
            Assert.DoesNotContain("alice", name);
            Assert.DoesNotContain("bob", name);
            Assert.DoesNotContain("identity.example", name);
        });
    }

    // @spec SITE-038 SITE-042
    [Fact]
    public async Task CreatePersistsVersionedProfileAndServerOwnedScopeWithoutRawIdentity()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");

        var created = await provider.CreateAsync(new("https://identity.example", "alice"), profile);
        var resource = client.GetResource("profiles", client.CreatedNames.Single());

        Assert.Equal("stable-instance", created.InstanceId);
        Assert.False(string.IsNullOrWhiteSpace(created.Generation));
        Assert.Equal(profile.GetRawText(), created.Profile.GetRawText());
        Assert.Equal("stable-instance", resource["spec"]!["instanceId"]!.GetValue<string>());
        Assert.False(resource.ToJsonString().Contains("alice", StringComparison.Ordinal));
        Assert.False(resource.ToJsonString().Contains("identity.example", StringComparison.Ordinal));
        await Assert.ThrowsAsync<UserProfileConflictException>(
            () => provider.CreateAsync(new("https://identity.example", "alice"), profile));
    }

    // @spec SITE-042 K8S-024
    [Fact]
    public async Task UpdateRequiresCurrentGenerationRotatesGenerationAndPreservesMigrationState()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");
        var created = await provider.CreateAsync(identity, profile);
        var migration = Json("""{"id":"migration-1","outcome":"imported"}""");

        var updated = await provider.UpdateAsync(identity, created.Generation, profile, migration);
        var emptyProfile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");
        var afterReset = await provider.UpdateAsync(identity, updated.Generation, emptyProfile, null);

        Assert.NotEqual(created.Generation, updated.Generation);
        Assert.NotEqual(updated.Generation, afterReset.Generation);
        Assert.Equal(migration.GetRawText(), afterReset.MigrationState?.GetRawText());
        Assert.Empty(afterReset.Profile.GetProperty("sites").EnumerateObject());
        await Assert.ThrowsAsync<UserProfileConflictException>(
            () => provider.UpdateAsync(identity, created.Generation, profile, null));
    }

    // @spec SITE-042 K8S-024
    [Fact]
    public async Task MultipleProviderInstancesCannotSilentlyOverwriteCreateOrUpdateRaces()
    {
        var client = new FakeResourceClient();
        var firstProvider = new KubernetesUserProfileProvider(Options, client);
        var secondProvider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");

        await Assert.ThrowsAsync<UserProfileConflictException>(() => Task.WhenAll(
            firstProvider.CreateAsync(identity, profile),
            secondProvider.CreateAsync(identity, profile)));
        Assert.Single(client.CreatedNames);

        var existing = await firstProvider.GetAsync(identity);
        Assert.NotNull(existing);
        client.SynchronizeNextTwoReads();
        async Task<bool> TryUpdate(KubernetesUserProfileProvider provider)
        {
            try
            {
                await provider.UpdateAsync(identity, existing.Generation, profile, null);
                return true;
            }
            catch (UserProfileConflictException)
            {
                return false;
            }
        }

        var outcomes = await Task.WhenAll(TryUpdate(firstProvider), TryUpdate(secondProvider));
        Assert.Single(outcomes, success => success);
        Assert.Single(outcomes, success => !success);
        Assert.Equal(2, client.ReplaceAttempts);
        Assert.Equal(1, client.SuccessfulReplacements);
    }

    // @spec SITE-042 SITE-044 K8S-024
    [Fact]
    public async Task CreatePersistsMigrationAndProfileAtomicallyAndResetPreservesIt()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var profile = Json("""{"schemaVersion":1,"settings":{"hideOfflineApps":false},"sites":{}}""");
        var migration = Json("""{"id":"migration-1","outcome":"imported"}""");

        var created = await provider.CreateAsync(identity, profile, migration);
        Assert.Equal(migration.GetRawText(), created.MigrationState?.GetRawText());
        var stored = client.GetResource("profiles", client.CreatedNames.Single());
        Assert.Equal("migration-1", stored["spec"]!["migrationState"]!["id"]!.GetValue<string>());
        Assert.False(stored["spec"]!["profile"]!["settings"]!["hideOfflineApps"]!.GetValue<bool>());
        var reset = await provider.UpdateAsync(identity, created.Generation,
            Json("""{"schemaVersion":1,"settings":{},"sites":{}}"""), null);
        Assert.Equal(migration.GetRawText(), reset.MigrationState?.GetRawText());
    }

    // @spec SITE-044 K8S-024
    [Fact]
    public async Task InvalidOrOversizedMigrationStateCannotEraseExistingState()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");
        var migration = Json("""{"id":"migration-1"}""");
        var created = await provider.CreateAsync(identity, profile, migration);
        foreach (var invalid in new[] { Json("null"), Json("[]"), Json("{\"data\":\"" + new string('x', 65536) + "\"}") })
        {
            await Assert.ThrowsAsync<UserProfileDataException>(
                () => provider.CreateAsync(new("https://identity.example", "bob"), profile, invalid));
            await Assert.ThrowsAsync<UserProfileDataException>(
                () => provider.UpdateAsync(identity, created.Generation, profile, invalid));
        }
        Assert.Equal(0, client.ReplaceAttempts);
        var stored = await provider.GetAsync(identity);
        Assert.Equal(migration.GetRawText(), stored!.MigrationState?.GetRawText());
    }

    // @spec K8S-024
    [Fact]
    public async Task MigrationMetadataAndCompleteResourceRespectUtf8Limits()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{}}""");
        var limit = Json("{\"v\":\"" + new string('x', 65528) + "\"}");
        Assert.Equal(65536, Encoding.UTF8.GetByteCount(limit.GetRawText()));
        await provider.CreateAsync(identity, profile, limit);
        await Assert.ThrowsAsync<UserProfileDataException>(
            () => provider.CreateAsync(new("https://identity.example", "bob"), profile,
                Json("{\"v\":\"" + new string('x', 65529) + "\"}")));
        var baselineClient = new FakeResourceClient();
        await new KubernetesUserProfileProvider(Options, baselineClient).CreateAsync(identity, profile);
        var atLimitLength = Options.InstanceId!.Length + 1024 * 1024 - baselineClient.LastCreatedSize;
        var atLimit = new KubernetesUserProfileProvider(
            new UserProfileStoreOptions { InstanceId = new string('i', atLimitLength), Namespace = "profiles" }, client);
        await atLimit.CreateAsync(identity, profile);
        Assert.Equal(1024 * 1024, client.LastCreatedSize);
        var aboveLimit = new KubernetesUserProfileProvider(
            new UserProfileStoreOptions { InstanceId = new string('i', atLimitLength + 1), Namespace = "profiles" }, client);
        await Assert.ThrowsAsync<UserProfileDataException>(() => aboveLimit.CreateAsync(identity, profile));
        Assert.Equal(2, client.CreatedNames.Count);
    }

    // @spec SITE-039 SITE-042
    [Fact]
    public async Task CreateRejectsOversizedProfileBeforeWriting()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var profile = Json(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            settings = new { },
            sites = new { },
            padding = new string('x', 256 * 1024)
        }));

        await Assert.ThrowsAsync<UserProfileDataException>(
            () => provider.CreateAsync(new("https://identity.example", "alice"), profile));
        Assert.Empty(client.CreatedNames);
    }

    // @spec SITE-038 SITE-039
    [Fact]
    public async Task CreateRejectsFutureSchemaAndInvalidPersonalSiteFields()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var identity = new UserProfileIdentity("https://identity.example", "alice");
        var invalidProfiles = new[]
        {
            Json("""{"schemaVersion":2,"settings":{},"sites":{}}"""),
            Json("""{"schemaVersion":"1","settings":{},"sites":{}}"""),
            Json("""{"schemaVersion":null,"settings":{},"sites":{}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-a52d-3d0c65d31a81":{"name":"FTP","url":"ftp://files.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"00000000-0000-0000-0000-000000000000":{"name":"Invalid UUID","url":"https://site.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-9b24-a52d-3d0c65d31a81":{"name":"Invalid version","url":"https://site.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-752d-3d0c65d31a81":{"name":"Invalid variant","url":"https://site.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"not-a-uuid":{"name":"Invalid ID","url":"https://site.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-a52d-3d0c65d31a81":{"name":"Managed fields","url":"https://site.example","roles":["admin"]}}}""")
        };

        foreach (var profile in invalidProfiles)
        {
            await Assert.ThrowsAsync<UserProfileDataException>(() => provider.CreateAsync(identity, profile));
        }
        Assert.Empty(client.CreatedNames);
    }

    // @spec SITE-039 K8S-024
    [Fact]
    public async Task CreateAcceptsCrdsUuidVersionAndVariantBoundaries()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{"F8A4508B-E0B7-8B24-B52D-3D0C65D31A81":{"name":"Site","url":"https://site.example"}}}""");
        var created = await provider.CreateAsync(new("https://identity.example", "alice"), profile);
        Assert.Equal(profile.GetRawText(), created.Profile.GetRawText());
    }

    // @spec SITE-039 K8S-024
    [Fact]
    public async Task NameLengthMatchesCrdsUnicodeCharacterLimit()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 61));
        var profile = Json(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            settings = new { },
            sites = new Dictionary<string, object>
            {
                ["f8a4508b-e0b7-4b24-a52d-3d0c65d31a81"] = new { name, url = "https://site.example" }
            }
        }));

        var created = await provider.CreateAsync(new("https://identity.example", "alice"), profile);

        Assert.Equal(name, created.Profile.GetProperty("sites")
            .GetProperty("f8a4508b-e0b7-4b24-a52d-3d0c65d31a81").GetProperty("name").GetString());
    }

    // @spec SITE-039 K8S-024
    [Fact]
    public async Task IconPatternRejectsFinalNewlineLikeTheCrdsPattern()
    {
        var client = new FakeResourceClient();
        var provider = new KubernetesUserProfileProvider(Options, client);
        var profile = Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-a52d-3d0c65d31a81":{"name":"Site","url":"https://site.example","icon":"bi bi-globe\n"}}}""");

        await Assert.ThrowsAsync<UserProfileDataException>(
            () => provider.CreateAsync(new("https://identity.example", "alice"), profile));
        Assert.Empty(client.CreatedNames);
    }

    // @spec SITE-042 K8S-024
    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task KubernetesWriteDistinguishesConflictsFromInvalidResources(HttpStatusCode status)
    {
        using var kubernetes = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" },
            new StatusHandler(status));
        var client = new KubernetesUserProfileResourceClient(() => kubernetes);
        var resource = Json("""{"apiVersion":"digitalfortress.swick.app/v1alpha1","kind":"DigitalFortressUserProfile","metadata":{"name":"profile","resourceVersion":"1"}}""");
        foreach (var write in new Func<Task>[]
        {
            () => client.CreateAsync("profiles", resource, default),
            () => client.ReplaceAsync("profiles", "profile", resource, default)
        })
        {
            if (status == HttpStatusCode.Conflict)
                await Assert.ThrowsAsync<UserProfileConflictException>(write);
            else
                await Assert.ThrowsAsync<UserProfileDataException>(write);
        }
    }

    // @spec K8S-024 K8S-029
    [Fact]
    public async Task KubernetesNotFoundBodyDistinguishesMissingProfileFromMissingCrd()
    {
        using var missingProfile = CreateKubernetesClient(HttpStatusCode.NotFound, "NotFound",
            "digitalfortressuserprofiles \"profile-test\" not found");
        var profileClient = new KubernetesUserProfileResourceClient(() => missingProfile);

        Assert.Null(await profileClient.GetAsync("profiles", "profile-test", default));
        await Assert.ThrowsAsync<UserProfileConflictException>(() =>
            profileClient.ReplaceAsync("profiles", "profile-test", Json("{}"), default));

        using var missingCrd = CreateKubernetesClient(HttpStatusCode.NotFound, "NotFound",
            "the server could not find the requested resource");
        var crdClient = new KubernetesUserProfileResourceClient(() => missingCrd);
        await Assert.ThrowsAsync<UserProfileUnavailableException>(() =>
            crdClient.GetAsync("profiles", "profile-test", default));
    }

    // @spec K8S-025 K8S-029 SITE-046
    [Fact]
    public async Task InvalidKubeconfigReportsProfileStorageUnavailable()
    {
        var originalKubeconfig = Environment.GetEnvironmentVariable("KUBECONFIG");
        var originalInClusterHost = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST");
        try
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", null);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UserProfile:InstanceId"] = Options.InstanceId,
                ["UserProfile:Namespace"] = Options.Namespace
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<KubernetesCatalogSnapshotStore>();
            services.AddSingleton<KubernetesCatalogWatcher>();
            services.AddHostedService(provider => provider.GetRequiredService<KubernetesCatalogWatcher>());
            services.AddKubernetesUserProfiles(configuration);
            using var providerServices = services.BuildServiceProvider();
            var provider = providerServices.GetRequiredService<IUserProfileProvider>();
            var hosted = providerServices.GetServices<IHostedService>().ToArray();
            Assert.Single(hosted.OfType<KubernetesCatalogWatcher>());
            Assert.Single(hosted.OfType<KubernetesUserProfileWatcher>());

            await Assert.ThrowsAsync<UserProfileUnavailableException>(() =>
                provider.GetAsync(new("https://identity.example", "alice")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", originalKubeconfig);
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", originalInClusterHost);
        }
    }

    // @spec K8S-025 K8S-029
    [Fact]
    public async Task MissingInstanceConfigurationFailsExplicitly()
    {
        var provider = new KubernetesUserProfileProvider(
            new UserProfileStoreOptions { Namespace = "profiles" },
            new FakeResourceClient());

        await Assert.ThrowsAsync<UserProfileUnavailableException>(
            () => provider.GetAsync(new("https://identity.example", "alice")));
    }

    private static JsonElement Json(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private sealed class StatusHandler(
        HttpStatusCode status,
        string reason = "Invalid",
        string message = "invalid profile resource") : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    apiVersion = "v1",
                    kind = "Status",
                    status = "Failure",
                    reason,
                    message,
                    code = (int)status
                }), Encoding.UTF8, "application/json")
            });
    }

    private static k8s.Kubernetes CreateKubernetesClient(HttpStatusCode status, string reason, string message) =>
        new(new KubernetesClientConfiguration { Host = "http://localhost" },
            new StatusHandler(status, reason, message));

    private sealed class FakeResourceClient : IUserProfileResourceClient
    {
        private readonly Dictionary<(string Namespace, string Name), JsonElement> _resources = [];
        private readonly object _lock = new();
        private int _resourceVersion;
        private int _readsToSynchronize;
        private TaskCompletionSource? _readsReady;
        public int ReplaceAttempts { get; private set; }
        public int SuccessfulReplacements { get; private set; }
        public int LastCreatedSize { get; private set; }

        public List<string> ReadNames { get; } = [];
        public List<string> CreatedNames { get; } = [];

        public void SynchronizeNextTwoReads()
        {
            _readsToSynchronize = 2;
            _readsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task<JsonElement?> GetAsync(string @namespace, string name, CancellationToken cancellationToken)
        {
            JsonElement? snapshot;
            Task? wait = null;
            lock (_lock)
            {
                ReadNames.Add(name);
                snapshot = _resources.TryGetValue((@namespace, name), out var resource) ? resource : null;
                if (_readsToSynchronize > 0)
                {
                    wait = _readsReady!.Task;
                    if (--_readsToSynchronize == 0) _readsReady.SetResult();
                }
            }
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            return snapshot;
        }

        public Task<JsonElement> CreateAsync(
            string @namespace, JsonElement resource, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                var name = resource.GetProperty("metadata").GetProperty("name").GetString()!;
                var key = (@namespace, name);
                if (_resources.ContainsKey(key))
                    throw new UserProfileConflictException("The profile already exists.");
                LastCreatedSize = Encoding.UTF8.GetByteCount(resource.GetRawText());
                var stored = SetResourceVersion(resource);
                _resources.Add(key, stored);
                CreatedNames.Add(name);
                return Task.FromResult(stored);
            }
        }

        public Task<JsonElement> ReplaceAsync(
            string @namespace, string name, JsonElement resource, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                ReplaceAttempts++;
                var key = (@namespace, name);
                if (!_resources.TryGetValue(key, out var current) ||
                    current.GetProperty("metadata").GetProperty("resourceVersion").GetString() !=
                    resource.GetProperty("metadata").GetProperty("resourceVersion").GetString())
                    throw new UserProfileConflictException("The profile changed during the update.");
                var stored = SetResourceVersion(resource);
                _resources[key] = stored;
                SuccessfulReplacements++;
                return Task.FromResult(stored);
            }
        }

        public JsonObject GetResource(string @namespace, string name) =>
            JsonNode.Parse(_resources[(@namespace, name)].GetRawText())!.AsObject();

        private JsonElement SetResourceVersion(JsonElement resource)
        {
            var json = JsonNode.Parse(resource.GetRawText())!.AsObject();
            json["metadata"]!["resourceVersion"] = (++_resourceVersion).ToString();
            return JsonDocument.Parse(json.ToJsonString()).RootElement.Clone();
        }
    }
}
