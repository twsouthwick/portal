using System.Security.Claims;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Validates and applies account Most Used changes for the signed-in identity.
/// </summary>
public sealed class UserSiteUsageService(IUserSiteUsageStore store, UserProfileStoreOptions options)
{
    internal const int MaxBatchKeys = 100;
    internal const int MaxIncrement = 10_000;

    public async Task<IReadOnlyDictionary<string, int>> GetAsync(
        ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        var identity = UserProfileService.ResolveIdentity(principal, options);
        var state = await store.GetAsync(identity, cancellationToken);
        return Snapshot(state);
    }

    // @spec SITE-050
    public async Task<IReadOnlyDictionary<string, int>> RecordAsync(
        ClaimsPrincipal principal, Guid batchId, IReadOnlyDictionary<string, int> increments,
        CancellationToken cancellationToken = default)
    {
        Validate(batchId, increments);
        var identity = UserProfileService.ResolveIdentity(principal, options);
        var operation = batchId.ToString("D");
        var timestamp = UserSiteUsageLimits.Timestamp(batchId);
        var stale = false;
        var state = await store.UpdateAsync(identity, state =>
        {
            stale = false;
            if (state.Operations.Contains(operation, StringComparer.OrdinalIgnoreCase)) return false;
            // An unknown batch no newer than an evicted one may already have been applied; reject it.
            if (timestamp <= state.EvictedThrough)
            {
                stale = true;
                return false;
            }
            foreach (var (key, increment) in increments)
                state.Counts[key] = UserSiteUsageLimits.Add(state.Counts.GetValueOrDefault(key), increment);
            state.Operations.Add(operation);
            return true;
        }, cancellationToken);
        if (stale)
            throw new UserProfileRequestException(409, "The Most Used batch is too old to apply safely.");
        return Snapshot(state);
    }

    // @spec SITE-052
    public async Task ClearAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        var identity = UserProfileService.ResolveIdentity(principal, options);
        await store.UpdateAsync(identity, state =>
        {
            if (state.Counts.Count == 0) return false;
            state.Counts.Clear();
            return true;
        }, cancellationToken);
    }

    private static void Validate(Guid id, IReadOnlyDictionary<string, int> values)
    {
        if (id.Version != 7)
            throw new UserProfileRequestException(400, "A Most Used batch requires a UUIDv7 identifier.");
        if (values.Count is 0 || values.Count > MaxBatchKeys)
            throw new UserProfileRequestException(400, $"A Most Used batch must contain 1 to {MaxBatchKeys} sites.");
        foreach (var (key, value) in values)
        {
            if (!UserSiteUsageLimits.IsValidKey(key) || value < 1 || value > MaxIncrement)
                throw new UserProfileRequestException(400, "A Most Used batch contains an invalid site or count.");
        }
    }

    private static IReadOnlyDictionary<string, int> Snapshot(UserSiteUsageState? state) =>
        state is null
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : new Dictionary<string, int>(state.Counts, StringComparer.Ordinal);
}
