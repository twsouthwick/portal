using System.Text.Json;
using System.Text.Json.Nodes;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Account-scoped Most Used counts with the idempotency history that protects them.
/// </summary>
public sealed class UserSiteUsageState
{
    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);
    public List<string> Operations { get; } = [];

    /// <summary>The newest UUIDv7 timestamp (Unix milliseconds) among evicted batch UUIDs.</summary>
    public long EvictedThrough { get; set; }
}

public interface IUserSiteUsageStore
{
    Task<UserSiteUsageState?> GetAsync(UserProfileIdentity identity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies <paramref name="mutate"/> to a fresh copy of the stored state and persists it when it
    /// reports a change. The mutation may run more than once when concurrent writers conflict.
    /// </summary>
    Task<UserSiteUsageState> UpdateAsync(
        UserProfileIdentity identity, Func<UserSiteUsageState, bool> mutate,
        CancellationToken cancellationToken = default);
}

internal static class UserSiteUsageLimits
{
    public const int MaxKeys = 500;
    public const int MaxKeyIdLength = 256;
    public const int MaxOperations = 128;
    public const string ManagedPrefix = "managed:";
    public const string PersonalPrefix = "personal:";

    public static bool IsValidKey(string? key)
    {
        if (key is null) return false;
        var id = key.StartsWith(ManagedPrefix, StringComparison.Ordinal) ? key[ManagedPrefix.Length..]
            : key.StartsWith(PersonalPrefix, StringComparison.Ordinal) ? key[PersonalPrefix.Length..]
            : null;
        return IsValidId(id);
    }

    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxKeyIdLength && !id.Any(char.IsControl);

    // @spec SITE-049
    public static void Normalize(UserSiteUsageState state)
    {
        if (state.Counts.Count > MaxKeys)
        {
            foreach (var key in state.Counts
                .OrderBy(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(state.Counts.Count - MaxKeys)
                .Select(pair => pair.Key)
                .ToArray())
            {
                state.Counts.Remove(key);
            }
        }
        if (state.Operations.Count > MaxOperations)
        {
            var evicted = state.Operations.Count - MaxOperations;
            foreach (var operation in state.Operations.Take(evicted))
                state.EvictedThrough = Math.Max(state.EvictedThrough, Timestamp(Guid.Parse(operation)));
            state.Operations.RemoveRange(0, evicted);
        }
    }

    // @spec SITE-050
    public static long Timestamp(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        long milliseconds = 0;
        for (var index = 0; index < 6; index++) milliseconds = (milliseconds << 8) | bytes[index];
        return milliseconds;
    }

    public static int Add(int current, int increment) =>
        (int)Math.Min(int.MaxValue, (long)current + increment);
}

/// <summary>
/// Stores account Most Used counts in namespaced <c>DigitalFortressUserUsage</c> resources beside profiles.
/// </summary>
// @spec SITE-049 SITE-053 K8S-033
public sealed class KubernetesUserSiteUsageStore(UserProfileStoreOptions options, IUserProfileResourceClient client)
    : IUserSiteUsageStore
{
    internal const string Plural = "digitalfortressuserusages";
    internal const int MaxAttempts = 6;

    public async Task<UserSiteUsageState?> GetAsync(
        UserProfileIdentity identity, CancellationToken cancellationToken = default)
    {
        var (instanceId, @namespace, name, hash) = ResolveScope(identity);
        return await client.GetAsync(@namespace, name, cancellationToken) is { } resource
            ? Read(resource, instanceId, hash)
            : null;
    }

    public async Task<UserSiteUsageState> UpdateAsync(
        UserProfileIdentity identity, Func<UserSiteUsageState, bool> mutate,
        CancellationToken cancellationToken = default)
    {
        var (instanceId, @namespace, name, hash) = ResolveScope(identity);
        for (var attempt = 1; ; attempt++)
        {
            var existing = await client.GetAsync(@namespace, name, cancellationToken);
            var state = existing is { } stored ? Read(stored, instanceId, hash) : new UserSiteUsageState();
            if (!mutate(state)) return state;
            UserSiteUsageLimits.Normalize(state);
            try
            {
                var resource = Write(@namespace, name, instanceId, hash, state,
                    existing is { } current ? ResourceVersion(current) : null);
                var saved = existing is null
                    ? await client.CreateAsync(@namespace, resource, cancellationToken)
                    : await client.ReplaceAsync(@namespace, name, resource, cancellationToken);
                return Read(saved, instanceId, hash);
            }
            catch (UserProfileConflictException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    private (string InstanceId, string Namespace, string Name, string Hash) ResolveScope(UserProfileIdentity identity)
    {
        var instanceId = options.InstanceId?.Trim();
        var @namespace = options.Namespace?.Trim();
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(@namespace))
            throw new UserProfileUnavailableException("Most Used storage is not configured.");
        KubernetesUserProfileProvider.ValidateIdentity(identity);
        var hash = KubernetesUserProfileProvider.IdentityHash(instanceId, identity);
        return (instanceId, @namespace, $"usage-{hash}", hash);
    }

    private static JsonElement Write(
        string @namespace, string name, string instanceId, string hash, UserSiteUsageState state, string? resourceVersion)
    {
        var metadata = new JsonObject { ["name"] = name, ["namespace"] = @namespace };
        if (resourceVersion is not null) metadata["resourceVersion"] = resourceVersion;
        var counts = new JsonObject();
        foreach (var (key, count) in state.Counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            counts[key] = count;
        var operations = new JsonArray();
        foreach (var operation in state.Operations) operations.Add((JsonNode)JsonValue.Create(operation));
        var resource = new JsonObject
        {
            ["apiVersion"] = $"{KubernetesUserProfileProvider.Group}/{KubernetesUserProfileProvider.Version}",
            ["kind"] = "DigitalFortressUserUsage",
            ["metadata"] = metadata,
            ["spec"] = new JsonObject
            {
                ["instanceId"] = instanceId,
                ["identityHash"] = hash,
                ["counts"] = counts,
                ["operations"] = operations,
                ["evictedThrough"] = state.EvictedThrough
            }
        };
        return JsonSerializer.SerializeToElement(resource, WebJsonContext.Default.JsonObject);
    }

    private static UserSiteUsageState Read(JsonElement resource, string instanceId, string hash)
    {
        if (resource.ValueKind != JsonValueKind.Object ||
            !resource.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object)
            throw Invalid();
        if (String(spec, "instanceId") != instanceId || String(spec, "identityHash") != hash)
            throw new UserProfileDataException("The stored Most Used scope does not match the requested account.");
        var state = new UserSiteUsageState();
        if (spec.TryGetProperty("counts", out var counts))
        {
            if (counts.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var property in counts.EnumerateObject())
            {
                if (!UserSiteUsageLimits.IsValidKey(property.Name) ||
                    property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt32(out var count) || count < 1 ||
                    !state.Counts.TryAdd(property.Name, count))
                    throw Invalid();
            }
        }
        if (spec.TryGetProperty("operations", out var operations))
        {
            if (operations.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (var operation in operations.EnumerateArray())
            {
                if (operation.ValueKind != JsonValueKind.String || !Guid.TryParse(operation.GetString(), out _))
                    throw Invalid();
                state.Operations.Add(operation.GetString()!);
            }
        }
        if (spec.TryGetProperty("evictedThrough", out var evictedThrough))
        {
            if (evictedThrough.ValueKind != JsonValueKind.Number ||
                !evictedThrough.TryGetInt64(out var through) || through < 0)
                throw Invalid();
            state.EvictedThrough = through;
        }
        if (state.Counts.Count > UserSiteUsageLimits.MaxKeys ||
            state.Operations.Count > UserSiteUsageLimits.MaxOperations)
            throw Invalid();
        return state;
    }

    private static string ResourceVersion(JsonElement resource) =>
        resource.TryGetProperty("metadata", out var metadata) && String(metadata, "resourceVersion") is { Length: > 0 } version
            ? version
            : throw new UserProfileDataException("The stored Most Used resource is missing its Kubernetes resource version.");

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static UserProfileDataException Invalid() => new("The stored Most Used resource is invalid.");
}

internal sealed class UnavailableUserSiteUsageStore : IUserSiteUsageStore
{
    private static UserProfileUnavailableException Unavailable() =>
        new("Most Used storage is not configured or available.");

    public Task<UserSiteUsageState?> GetAsync(UserProfileIdentity identity, CancellationToken cancellationToken = default) =>
        Task.FromException<UserSiteUsageState?>(Unavailable());

    public Task<UserSiteUsageState> UpdateAsync(
        UserProfileIdentity identity, Func<UserSiteUsageState, bool> mutate, CancellationToken cancellationToken = default) =>
        Task.FromException<UserSiteUsageState>(Unavailable());
}
