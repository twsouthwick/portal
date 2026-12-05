using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using k8s;
using k8s.Autorest;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DigitalFortress.Web.Services;

public sealed class UserProfileStoreOptions
{
    public string? InstanceId { get; set; }
    public string? Namespace { get; set; }
}

public sealed record UserProfileIdentity(string Issuer, string Subject);

public sealed record UserProfileRecord(
    string InstanceId,
    string Generation,
    JsonElement Profile,
    JsonElement? MigrationState);

public interface IUserProfileProvider
{
    Task<UserProfileRecord?> GetAsync(UserProfileIdentity identity, CancellationToken cancellationToken = default);

    Task<UserProfileRecord> CreateAsync(
        UserProfileIdentity identity, JsonElement profile, JsonElement? migrationState = null,
        CancellationToken cancellationToken = default);

    Task<UserProfileRecord> UpdateAsync(
        UserProfileIdentity identity,
        string expectedGeneration,
        JsonElement profile,
        JsonElement? migrationState,
        CancellationToken cancellationToken = default);
}

public interface IUserProfileResourceClient
{
    Task<JsonElement?> GetAsync(string @namespace, string name, CancellationToken cancellationToken);

    Task<JsonElement> CreateAsync(
        string @namespace, JsonElement resource, CancellationToken cancellationToken);

    Task<JsonElement> ReplaceAsync(
        string @namespace, string name, JsonElement resource, CancellationToken cancellationToken);
}

public sealed class UserProfileUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
}

public sealed class UserProfileConflictException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
}

public sealed class UserProfileDataException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
}

/// <summary>
/// Stores account profiles in namespaced Kubernetes custom resources.
/// </summary>
// @spec SITE-038 SITE-042 K8S-024 K8S-025 K8S-026 K8S-029
public sealed class KubernetesUserProfileProvider(
    UserProfileStoreOptions options,
    IUserProfileResourceClient client) : IUserProfileProvider
{
    internal const string Group = "digitalfortress.swick.app";
    internal const string Version = "v1alpha1";
    internal const string Plural = "digitalfortressuserprofiles";
    internal const int MaxProfileBytes = 256 * 1024;
    internal const int MaxMigrationStateBytes = 64 * 1024;
    internal const int MaxResourceBytes = 1024 * 1024;
    internal const int SupportedSchemaVersion = 1;
    private const int MaxSites = 100;

    public async Task<UserProfileRecord?> GetAsync(
        UserProfileIdentity identity, CancellationToken cancellationToken = default)
    {
        var (instanceId, @namespace, name, identityHash) = ResolveScope(identity);
        var resource = await client.GetAsync(@namespace, name, cancellationToken);
        return resource is { } value
            ? ReadRecord(value, instanceId, identityHash)
            : null;
    }

    public async Task<UserProfileRecord> CreateAsync(
        UserProfileIdentity identity, JsonElement profile, JsonElement? migrationState = null,
        CancellationToken cancellationToken = default)
    {
        var (instanceId, @namespace, name, identityHash) = ResolveScope(identity);
        ValidateProfile(profile);
        ValidateMigrationState(migrationState);
        var generation = NewGeneration();
        var resource = CreateResource(@namespace, name, instanceId, identityHash, generation, profile, migrationState, null);
        var created = await client.CreateAsync(@namespace, ToElement(resource), cancellationToken);
        return ReadRecord(created, instanceId, identityHash);
    }

    public async Task<UserProfileRecord> UpdateAsync(
        UserProfileIdentity identity,
        string expectedGeneration,
        JsonElement profile,
        JsonElement? migrationState,
        CancellationToken cancellationToken = default)
    {
        var (instanceId, @namespace, name, identityHash) = ResolveScope(identity);
        if (string.IsNullOrWhiteSpace(expectedGeneration))
        {
            throw new UserProfileConflictException("A profile generation is required for an update.");
        }
        ValidateProfile(profile);
        ValidateMigrationState(migrationState);

        var existing = await client.GetAsync(@namespace, name, cancellationToken)
            ?? throw new UserProfileConflictException("The profile no longer exists.");
        var current = ReadRecord(existing, instanceId, identityHash);
        if (!string.Equals(current.Generation, expectedGeneration, StringComparison.Ordinal))
        {
            throw new UserProfileConflictException("The profile has changed since it was read.");
        }

        var resourceVersion = ReadResourceVersion(existing);
        var updated = CreateResource(
            @namespace,
            name,
            instanceId,
            identityHash,
            NewGeneration(),
            profile,
            migrationState ?? current.MigrationState,
            resourceVersion);
        var result = await client.ReplaceAsync(@namespace, name, ToElement(updated), cancellationToken);
        return ReadRecord(result, instanceId, identityHash);
    }

    private (string InstanceId, string Namespace, string Name, string IdentityHash) ResolveScope(
        UserProfileIdentity identity)
    {
        var instanceId = options.InstanceId?.Trim();
        var @namespace = options.Namespace?.Trim();
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(@namespace))
        {
            throw new UserProfileUnavailableException("User profile storage is not configured.");
        }
        ValidateIdentity(identity);
        var hash = IdentityHash(instanceId, identity);
        return (instanceId, @namespace, $"profile-{hash}", hash);
    }

    private static void ValidateIdentity(UserProfileIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(identity.Issuer) ||
            !Uri.TryCreate(identity.Issuer, UriKind.Absolute, out var issuer) ||
            issuer.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(issuer.UserInfo) ||
            !string.IsNullOrEmpty(issuer.Fragment) ||
            string.IsNullOrWhiteSpace(identity.Subject))
        {
            throw new UserProfileDataException("The validated issuer and subject are required for profile storage.");
        }
    }

    private static string IdentityHash(string instanceId, UserProfileIdentity identity)
    {
        using var buffer = new MemoryStream();
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var value in new[] { instanceId, identity.Issuer, identity.Subject })
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            buffer.Write(length);
            buffer.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    private static JsonObject CreateResource(
        string @namespace,
        string name,
        string instanceId,
        string identityHash,
        string generation,
        JsonElement profile,
        JsonElement? migrationState,
        string? resourceVersion)
    {
        var metadata = new JsonObject
        {
            ["name"] = name,
            ["namespace"] = @namespace
        };
        if (resourceVersion is not null)
        {
            metadata["resourceVersion"] = resourceVersion;
        }

        var spec = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["identityHash"] = identityHash,
            ["generation"] = generation,
            ["profile"] = JsonNode.Parse(profile.GetRawText())
        };
        if (migrationState is { } migration)
        {
            spec["migrationState"] = JsonNode.Parse(migration.GetRawText());
        }

        return new JsonObject
        {
            ["apiVersion"] = $"{Group}/{Version}",
            ["kind"] = "DigitalFortressUserProfile",
            ["metadata"] = metadata,
            ["spec"] = spec
        };
    }

    private static UserProfileRecord ReadRecord(JsonElement resource, string instanceId, string identityHash)
    {
        if (resource.ValueKind != JsonValueKind.Object ||
            !resource.TryGetProperty("spec", out var spec) ||
            spec.ValueKind != JsonValueKind.Object)
        {
            throw new UserProfileDataException("The stored profile resource is invalid.");
        }

        var storedInstance = GetString(spec, "instanceId");
        var storedHash = GetString(spec, "identityHash");
        if (!string.Equals(storedInstance, instanceId, StringComparison.Ordinal) ||
            !string.Equals(storedHash, identityHash, StringComparison.Ordinal))
        {
            throw new UserProfileDataException("The stored profile scope does not match the requested account.");
        }

        var generation = GetString(spec, "generation");
        if (string.IsNullOrWhiteSpace(generation) ||
            !spec.TryGetProperty("profile", out var profile))
        {
            throw new UserProfileDataException("The stored profile resource is missing required data.");
        }
        ValidateProfile(profile);

        JsonElement? migrationState = null;
        if (spec.TryGetProperty("migrationState", out var migration))
        {
            ValidateMigrationState(migration);
            migrationState = migration.Clone();
        }

        return new UserProfileRecord(instanceId, generation, profile.Clone(), migrationState);
    }

    private static void ValidateProfile(JsonElement profile)
    {
        if (profile.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("schemaVersion", out var schemaVersion) ||
            schemaVersion.ValueKind != JsonValueKind.Number ||
            !schemaVersion.TryGetInt32(out var version) ||
            version != SupportedSchemaVersion ||
            !profile.TryGetProperty("settings", out var settings) ||
            settings.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("sites", out var sites) ||
            sites.ValueKind != JsonValueKind.Object)
        {
            throw new UserProfileDataException("A profile must use the supported schema version and contain settings and sites objects.");
        }

        if (JsonSerializer.SerializeToUtf8Bytes(profile, WebJsonContext.Default.JsonElement).Length > MaxProfileBytes)
        {
            throw new UserProfileDataException($"A profile cannot exceed {MaxProfileBytes} UTF-8 bytes.");
        }

        var siteProperties = sites.EnumerateObject().Take(MaxSites + 1).ToArray();
        if (siteProperties.Length > MaxSites)
        {
            throw new UserProfileDataException($"A profile cannot contain more than {MaxSites} personal sites.");
        }

        foreach (var site in siteProperties)
        {
            ValidateSite(site.Name, site.Value);
        }

        foreach (var setting in settings.EnumerateObject())
        {
            if (setting.Name != "hideOfflineApps" || setting.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new UserProfileDataException($"Profile setting '{setting.Name}' is not supported.");
            }
        }
    }

    private static void ValidateSite(string id, JsonElement site)
    {
        if (!Guid.TryParseExact(id, "D", out _) ||
            id[14] is < '1' or > '8' ||
            id[19] is not ('8' or '9' or 'a' or 'A' or 'b' or 'B') ||
            site.ValueKind != JsonValueKind.Object ||
            !site.TryGetProperty("name", out var name) ||
            name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) ||
            CountRunes(name.GetString()!) > 120 ||
            !site.TryGetProperty("url", out var url) ||
            url.ValueKind != JsonValueKind.String ||
            Encoding.UTF8.GetByteCount(url.GetString()!) > 2048 ||
            !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new UserProfileDataException($"Personal site '{id}' has an invalid ID, name, or URL.");
        }

        if (site.TryGetProperty("description", out var description) &&
            (description.ValueKind != JsonValueKind.String ||
             Encoding.UTF8.GetByteCount(description.GetString()!) > 2000))
        {
            throw new UserProfileDataException($"Personal site '{id}' has an invalid description.");
        }

        if (site.TryGetProperty("icon", out var icon) &&
            (icon.ValueKind != JsonValueKind.String ||
             Encoding.UTF8.GetByteCount(icon.GetString()!) > 64 ||
             !Regex.IsMatch(icon.GetString()!, @"\Abi bi-[a-z0-9-]+\z", RegexOptions.CultureInvariant)))
        {
            throw new UserProfileDataException($"Personal site '{id}' has an invalid icon.");
        }

        if (site.TryGetProperty("categories", out var categories))
        {
            if (categories.ValueKind != JsonValueKind.Array || categories.GetArrayLength() > 20)
            {
                throw new UserProfileDataException($"Personal site '{id}' has invalid categories.");
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var category in categories.EnumerateArray())
            {
                if (category.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(category.GetString()) ||
                    Encoding.UTF8.GetByteCount(category.GetString()!) > 64 ||
                    !names.Add(category.GetString()!))
                {
                    throw new UserProfileDataException($"Personal site '{id}' has invalid or duplicate categories.");
                }
            }
        }

        foreach (var property in site.EnumerateObject())
        {
            if (property.Name is not ("name" or "url" or "description" or "icon" or "categories"))
            {
                throw new UserProfileDataException($"Personal site '{id}' contains unsupported field '{property.Name}'.");
            }
        }
    }

    private static string ReadResourceVersion(JsonElement resource)
    {
        if (resource.TryGetProperty("metadata", out var metadata) &&
            GetString(metadata, "resourceVersion") is { Length: > 0 } resourceVersion)
        {
            return resourceVersion;
        }
        throw new UserProfileDataException("The stored profile resource is missing its Kubernetes resource version.");
    }

    private static string NewGeneration() => Guid.NewGuid().ToString("N");

    private static int CountRunes(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
            count++;
        return count;
    }

    private static void ValidateMigrationState(JsonElement? migrationState)
    {
        if (migrationState is not { } migration)
            return;
        if (migration.ValueKind != JsonValueKind.Object ||
            JsonSerializer.SerializeToUtf8Bytes(migration, WebJsonContext.Default.JsonElement).Length > MaxMigrationStateBytes)
        {
            throw new UserProfileDataException(
                $"Migration state must be an object of at most {MaxMigrationStateBytes} UTF-8 bytes.");
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement ToElement(JsonObject value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, WebJsonContext.Default.JsonObject);
        if (bytes.Length > MaxResourceBytes)
            throw new UserProfileDataException($"A profile resource cannot exceed {MaxResourceBytes} UTF-8 bytes.");
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }
}

public sealed class KubernetesUserProfileResourceClient(Func<IKubernetes> kubernetesFactory)
    : IUserProfileResourceClient
{
    private readonly object _lock = new();
    private IKubernetes? _kubernetes;

    public async Task<JsonElement?> GetAsync(
        string @namespace, string name, CancellationToken cancellationToken)
    {
        try
        {
            var resource = await GetClient().CustomObjects.GetNamespacedCustomObjectAsync<JsonElement>(
                KubernetesUserProfileProvider.Group,
                KubernetesUserProfileProvider.Version,
                @namespace,
                KubernetesUserProfileProvider.Plural,
                name,
                cancellationToken);
            return resource.Clone();
        }
        catch (HttpOperationException exception) when (IsMissingProfile(exception, name))
        {
            return null;
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UserProfileUnavailableException(
                "The profile resource is not available in Kubernetes; verify the profile CRD and namespace.",
                exception);
        }
        catch (HttpOperationException exception)
        {
            throw new UserProfileUnavailableException("Could not read the user profile from Kubernetes.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new UserProfileUnavailableException("Could not connect to Kubernetes profile storage.", exception);
        }
    }

    public async Task<JsonElement> CreateAsync(
        string @namespace, JsonElement resource, CancellationToken cancellationToken)
    {
        try
        {
            var created = await GetClient().CustomObjects.CreateNamespacedCustomObjectAsync<JsonElement>(
                resource,
                KubernetesUserProfileProvider.Group,
                KubernetesUserProfileProvider.Version,
                @namespace,
                KubernetesUserProfileProvider.Plural,
                cancellationToken: cancellationToken);
            return created.Clone();
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            throw new UserProfileConflictException("The profile was created by another writer.", exception);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new UserProfileDataException("Kubernetes rejected the profile resource as invalid.", exception);
        }
        catch (HttpOperationException exception)
        {
            throw new UserProfileUnavailableException("Could not create the user profile in Kubernetes.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new UserProfileUnavailableException("Could not connect to Kubernetes profile storage.", exception);
        }
    }

    public async Task<JsonElement> ReplaceAsync(
        string @namespace, string name, JsonElement resource, CancellationToken cancellationToken)
    {
        try
        {
            var replaced = await GetClient().CustomObjects.ReplaceNamespacedCustomObjectAsync<JsonElement>(
                resource,
                KubernetesUserProfileProvider.Group,
                KubernetesUserProfileProvider.Version,
                @namespace,
                KubernetesUserProfileProvider.Plural,
                name,
                cancellationToken: cancellationToken);
            return replaced.Clone();
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            throw new UserProfileConflictException("The profile changed during the update.", exception);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new UserProfileDataException("Kubernetes rejected the profile resource as invalid.", exception);
        }
        catch (HttpOperationException exception) when (IsMissingProfile(exception, name))
        {
            throw new UserProfileConflictException("The profile was removed during the update.", exception);
        }
        catch (HttpOperationException exception)
        {
            throw new UserProfileUnavailableException("Could not update the user profile in Kubernetes.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new UserProfileUnavailableException("Could not connect to Kubernetes profile storage.", exception);
        }
    }

    private IKubernetes GetClient()
    {
        lock (_lock)
        {
            return _kubernetes ??= kubernetesFactory();
        }
    }

    private static bool IsMissingProfile(HttpOperationException exception, string name)
    {
        if (exception.Response?.StatusCode != HttpStatusCode.NotFound)
            return false;

        string? reason = null;
        string? message = null;
        if (exception.Body is k8s.Models.V1Status body)
        {
            reason = body.Reason;
            message = body.Message;
        }
        else if (!string.IsNullOrEmpty(exception.Response.Content))
        {
            try
            {
                using var document = JsonDocument.Parse(exception.Response.Content);
                var response = document.RootElement;
                if (response.ValueKind == JsonValueKind.Object)
                {
                    reason = response.TryGetProperty("reason", out var reasonValue) &&
                        reasonValue.ValueKind == JsonValueKind.String
                            ? reasonValue.GetString()
                            : null;
                    message = response.TryGetProperty("message", out var messageValue) &&
                        messageValue.ValueKind == JsonValueKind.String
                            ? messageValue.GetString()
                            : null;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return reason == "NotFound" &&
            message is not null &&
            message.Contains(KubernetesUserProfileProvider.Plural, StringComparison.Ordinal) &&
            message.Contains(name, StringComparison.Ordinal) &&
            message.Contains("not found", StringComparison.OrdinalIgnoreCase);
    }
}

public static class UserProfileProviderExtensions
{
    public static IServiceCollection AddKubernetesUserProfiles(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = configuration.GetSection("UserProfile").Get<UserProfileStoreOptions>()
            ?? new UserProfileStoreOptions();
        services.TryAddSingleton(options);
        if (string.IsNullOrWhiteSpace(options.InstanceId) ||
            string.IsNullOrWhiteSpace(options.Namespace) ||
            !HasKubernetesConfiguration())
        {
            services.TryAddSingleton<IUserProfileProvider, UnavailableUserProfileProvider>();
            return services;
        }

        services.TryAddSingleton<IUserProfileResourceClient>(_ =>
            new KubernetesUserProfileResourceClient(CreateKubernetesClient));
        services.TryAddSingleton<IUserProfileProvider, KubernetesUserProfileProvider>();
        return services;
    }

    private static bool HasKubernetesConfiguration() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBECONFIG")) ||
        File.Exists(KubernetesClientConfiguration.KubeConfigDefaultLocation);

    private static IKubernetes CreateKubernetesClient()
    {
        try
        {
            var configuration = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildDefaultConfig();
            return new k8s.Kubernetes(configuration);
        }
        catch (k8s.Exceptions.KubeConfigException exception)
        {
            throw new UserProfileUnavailableException("Could not configure Kubernetes profile storage.", exception);
        }
    }

    private sealed class UnavailableUserProfileProvider : IUserProfileProvider
    {
        private static UserProfileUnavailableException Unavailable() =>
            new("Kubernetes user profile storage is not configured or available.");

        public Task<UserProfileRecord?> GetAsync(
            UserProfileIdentity identity, CancellationToken cancellationToken = default) =>
            Task.FromException<UserProfileRecord?>(Unavailable());

        public Task<UserProfileRecord> CreateAsync(
            UserProfileIdentity identity, JsonElement profile, JsonElement? migrationState = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<UserProfileRecord>(Unavailable());

        public Task<UserProfileRecord> UpdateAsync(
            UserProfileIdentity identity,
            string expectedGeneration,
            JsonElement profile,
            JsonElement? migrationState,
            CancellationToken cancellationToken = default) =>
            Task.FromException<UserProfileRecord>(Unavailable());
    }
}
