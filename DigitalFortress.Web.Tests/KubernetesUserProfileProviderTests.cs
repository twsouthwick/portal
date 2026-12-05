using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalFortress.Web.Services;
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
        await Assert.ThrowsAsync<UserProfileConflictException>(() => Task.WhenAll(
            firstProvider.UpdateAsync(identity, existing.Generation, profile, null),
            secondProvider.UpdateAsync(identity, existing.Generation, profile, null)));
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
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-a52d-3d0c65d31a81":{"name":"FTP","url":"ftp://files.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"not-a-uuid":{"name":"Invalid ID","url":"https://site.example"}}}"""),
            Json("""{"schemaVersion":1,"settings":{},"sites":{"f8a4508b-e0b7-4b24-a52d-3d0c65d31a81":{"name":"Managed fields","url":"https://site.example","roles":["admin"]}}}""")
        };

        foreach (var profile in invalidProfiles)
        {
            await Assert.ThrowsAsync<UserProfileDataException>(() => provider.CreateAsync(identity, profile));
        }
        Assert.Empty(client.CreatedNames);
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

    private sealed class FakeResourceClient : IUserProfileResourceClient
    {
        private readonly Dictionary<(string Namespace, string Name), JsonElement> _resources = [];
        private int _resourceVersion;

        public List<string> ReadNames { get; } = [];
        public List<string> CreatedNames { get; } = [];

        public Task<JsonElement?> GetAsync(string @namespace, string name, CancellationToken cancellationToken)
        {
            ReadNames.Add(name);
            return Task.FromResult(_resources.TryGetValue((@namespace, name), out var resource)
                ? (JsonElement?)resource
                : null);
        }

        public Task<JsonElement> CreateAsync(
            string @namespace, JsonElement resource, CancellationToken cancellationToken)
        {
            var name = resource.GetProperty("metadata").GetProperty("name").GetString()!;
            var key = (@namespace, name);
            if (_resources.ContainsKey(key))
            {
                throw new UserProfileConflictException("The profile already exists.");
            }

            var stored = SetResourceVersion(resource);
            _resources.Add(key, stored);
            CreatedNames.Add(name);
            return Task.FromResult(stored);
        }

        public Task<JsonElement> ReplaceAsync(
            string @namespace, string name, JsonElement resource, CancellationToken cancellationToken)
        {
            var key = (@namespace, name);
            if (!_resources.TryGetValue(key, out var current) ||
                current.GetProperty("metadata").GetProperty("resourceVersion").GetString() !=
                resource.GetProperty("metadata").GetProperty("resourceVersion").GetString())
            {
                throw new UserProfileConflictException("The profile changed during the update.");
            }

            var stored = SetResourceVersion(resource);
            _resources[key] = stored;
            return Task.FromResult(stored);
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
