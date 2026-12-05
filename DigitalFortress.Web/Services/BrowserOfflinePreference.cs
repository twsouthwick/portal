using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalFortress.Web.Browser;
using Microsoft.JSInterop;

namespace DigitalFortress.Web.Services;

public sealed class BrowserOfflinePreference : IDisposable
{
    private readonly UserProfileService profiles;
    private readonly IPreferenceMigrationStorage storage;
    private readonly ILogger<BrowserOfflinePreference> logger;
    private readonly BrowserProfileSnapshots? snapshots;
    private ClaimsPrincipal? principal;
    private UserProfileSnapshot? snapshot;
    private string? instanceId;
    private string? draftETag;
    private UserProfileSnapshot? pendingSnapshot;
    private Exception? pendingFailure;
    private long pendingRevision;
    private bool liveReadFailed;
    private int revision;

    public BrowserOfflinePreference(UserProfileService profiles, IPreferenceMigrationStorage storage,
        ILogger<BrowserOfflinePreference> logger, BrowserProfileSnapshots? snapshots = null)
    {
        this.profiles = profiles;
        this.storage = storage;
        this.logger = logger;
        this.snapshots = snapshots;
        if (snapshots is not null)
        {
            snapshots.Saved += Adopt;
            snapshots.ReadFailed += OnReadFailed;
        }
    }

    public event Action? Changed;

    public bool Value { get; private set; }
    public bool IsLoaded => snapshot is not null;
    public bool IsBusy { get; private set; }
    public bool IsUnsaved { get; private set; }
    public string? Error { get; private set; }
    public string? MigrationError { get; private set; }

    public bool IsFor(ClaimsPrincipal user) => BrowserProfileSnapshots.SameAccount(principal, user);

    // @spec UX-028 UX-032
    public void Clear()
    {
        InvalidatePending();
        principal = null;
        snapshot = null;
        instanceId = null;
        draftETag = null;
        pendingSnapshot = null;
        pendingFailure = null;
        liveReadFailed = false;
        Value = false;
        IsBusy = false;
        IsUnsaved = false;
        Error = null;
        MigrationError = null;
        Notify();
    }

    public void InvalidatePending() => Interlocked.Increment(ref revision);

    // @spec UX-024 UX-028 UX-031 UX-032
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        Clear();
        var operation = Volatile.Read(ref revision);
        principal = user;
        IsBusy = true;
        Notify();
        try
        {
            var authenticated = user.Identities.Where(identity => identity.IsAuthenticated).ToArray();
            var issuers = authenticated.SelectMany(identity => identity.FindAll("iss")).Select(claim => claim.Value).ToArray();
            var subjects = authenticated.SelectMany(identity => identity.FindAll("sub")).Select(claim => claim.Value).ToArray();
            var account = issuers.Length == 1 && subjects.Length == 1
                ? Hash(new JsonObject { ["Issuer"] = issuers[0], ["Subject"] = subjects[0] })
                : null;
            if (account is not null)
            {
                try
                {
                    // Abandon another account's journal even if this account's profile cannot load.
                    await storage.AbandonForeignAsync(account);
                }
                catch (JSException ex)
                {
                    if (!Current(operation)) return;
                    logger.LogWarning(ex, "Hide offline apps legacy migration abandonment failed");
                    MigrationError = $"Legacy preference migration could not finish. Refresh to retry. {ex.Message}";
                }
                if (!Current(operation)) return;
            }
            var loaded = await ReadAsync(user, operation);
            if (!Current(operation) || loaded is null) return;
            Apply(loaded);
            var migrationCommitted = false;
            try
            {
                if (account is null || MigrationError is not null) return;
                var scope = Hash(new JsonObject
                {
                    ["Instance"] = loaded.Profile.GetProperty("instanceId").GetString(),
                    ["Issuer"] = issuers[0],
                    ["Subject"] = subjects[0]
                });
                var migration = await storage.ClaimAsync(scope, account);
                if (!Current(operation) || migration is null) return;
                var request = JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["idempotencyId"] = migration.Id, ["hideOfflineApps"] = migration.Value
                }, WebJsonContext.Default.JsonObject);
                UserProfileMigration result;
                var beforeWrite = snapshots?.Revision ?? 0;
                try
                {
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                catch (UserProfileRequestException ex) when (ex.StatusCode == 412)
                {
                    loaded = await ReadAsync(user, operation);
                    if (!Current(operation) || loaded is null) return;
                    Apply(loaded);
                    beforeWrite = snapshots?.Revision ?? 0;
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                migrationCommitted = true;
                if (!Current(operation)) return;
                var latest = snapshots is null
                    ? result.Snapshot
                    : await snapshots.CompleteWriteAsync(profiles, this, user, result.Snapshot,
                        beforeWrite, () => Current(operation));
                if (!Current(operation) || latest is null) return;
                Apply(latest);
                await storage.CompleteAsync(migration.Id);
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                if (!Current(operation)) return;
                if (migrationCommitted && BrowserProfileSnapshots.IsProfileFailure(ex))
                {
                    SetFailure(ex);
                    snapshots?.ReportFailure(this, user, profiles.InstanceId, ex);
                }
                logger.LogWarning(ex, "Hide offline apps legacy migration failed");
                MigrationError = $"Legacy preference migration could not finish. Refresh to retry. {ex.Message}";
                if (ex is UserProfileUnavailableException && !migrationCommitted) SetFailure(ex);
            }
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (!Current(operation)) return;
            logger.LogWarning(ex, "Account preference loading failed");
            SetFailure(ex);
        }
        finally
        {
            if (Current(operation))
            {
                IsBusy = false;
                ApplyPending();
                Notify();
            }
        }
    }

    // @spec UX-028 UX-033
    public async Task SaveAsync(bool value)
    {
        if (IsBusy || snapshot is null || principal is null) return;
        var operation = Volatile.Read(ref revision);
        var user = principal;
        draftETag ??= snapshot.ETag;
        var tag = draftETag;
        Value = value;
        IsUnsaved = true;
        Error = null;
        IsBusy = true;
        Notify();
        var beforeWrite = snapshots?.Revision ?? 0;
        var committed = false;
        try
        {
            var saved = await profiles.PatchAsync(user, tag,
                HideOfflineAppsPatch(value));
            committed = true;
            if (!Current(operation)) return;
            var latest = snapshots is null
                ? saved
                : await snapshots.CompleteWriteAsync(profiles, this, user, saved,
                    beforeWrite, () => Current(operation));
            if (!Current(operation) || latest is null) return;
            Apply(latest);
            IsUnsaved = false;
            draftETag = null;
        }
        catch (UserProfileRequestException ex) when (!committed && ex.StatusCode == 412)
        {
            if (!Current(operation)) return;
            logger.LogWarning(ex, "Account preference save was stale");
            Error = "Unsaved: the profile changed in another session. Retry save or refresh to use the server preference.";
            try
            {
                var latest = await ReadAsync(user, operation);
                if (Current(operation) && latest is not null)
                {
                    snapshot = latest;
                    instanceId = BrowserProfileSnapshots.Instance(latest);
                    draftETag = latest.ETag;
                }
            }
            catch (Exception refreshError) when (IsExpectedFailure(refreshError))
            {
                if (!Current(operation)) return;
                logger.LogWarning(refreshError, "Account preference conflict refresh failed");
                snapshot = null;
                Error = "Unsaved: the profile changed and could not be refreshed. Refresh before retrying.";
            }
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (!Current(operation)) return;
            if (committed)
            {
                logger.LogWarning(ex, "Account preference was saved but the latest profile could not be refreshed");
                IsUnsaved = false;
                draftETag = null;
                SetFailure(ex);
                Error = $"Preference was saved, but the latest profile could not be refreshed. Refresh to reload. {ex.Message}";
                snapshots?.ReportFailure(this, user, profiles.InstanceId, ex);
                return;
            }
            logger.LogWarning(ex, "Account preference save failed");
            if (ex is UserProfileUnavailableException) snapshot = null;
            Error = snapshot is null
                ? $"Unsaved: account preference unavailable. Refresh before retrying. {ex.Message}"
                : $"Unsaved: account preference could not be saved. {ex.Message}";
        }
        finally
        {
            if (Current(operation))
            {
                IsBusy = false;
                ApplyPending();
                Notify();
            }
        }
    }

    internal static JsonElement HideOfflineAppsPatch(bool value) => JsonSerializer.SerializeToElement(
        new JsonObject { ["settings"] = new JsonObject { ["hideOfflineApps"] = value } },
        WebJsonContext.Default.JsonObject);

    private static string Hash(JsonObject value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, WebJsonContext.Default.JsonObject)));

    public void Dispose()
    {
        InvalidatePending();
        if (snapshots is not null)
        {
            snapshots.Saved -= Adopt;
            snapshots.ReadFailed -= OnReadFailed;
        }
    }

    // @spec UX-029 UX-031 UX-033 UX-034
    private void Adopt(object sender, ClaimsPrincipal user, UserProfileSnapshot saved)
    {
        if (ReferenceEquals(sender, this) || !BrowserProfileSnapshots.SameAccount(principal, user) ||
            profiles.InstanceId != BrowserProfileSnapshots.Instance(saved) ||
            instanceId is not null && instanceId != BrowserProfileSnapshots.Instance(saved)) return;
        if (IsBusy)
        {
            pendingSnapshot = saved;
            pendingFailure = null;
            pendingRevision = snapshots!.Revision;
            return;
        }
        AdoptSaved(saved);
        Notify();
    }

    private void OnReadFailed(object sender, ClaimsPrincipal user, Exception exception)
    {
        if (ReferenceEquals(sender, this) || !BrowserProfileSnapshots.SameAccount(principal, user)) return;
        if (IsBusy)
        {
            pendingSnapshot = null;
            pendingFailure = exception;
            pendingRevision = snapshots!.Revision;
            return;
        }
        SetFailure(exception);
        Notify();
    }

    private void ApplyPending()
    {
        if (snapshots is not null && pendingRevision == snapshots.Revision)
        {
            if (pendingSnapshot is { } saved) AdoptSaved(saved);
            if (pendingFailure is { } failure) SetFailure(failure);
        }
        pendingSnapshot = null;
        pendingFailure = null;
    }

    private void AdoptSaved(UserProfileSnapshot saved)
    {
        if (IsUnsaved)
        {
            if (snapshot is null)
            {
                snapshot = saved;
                instanceId = BrowserProfileSnapshots.Instance(saved);
                Error = "Unsaved: the profile is available again. Retry save or refresh to use the server preference.";
            }
        }
        else
        {
            Apply(saved);
            if (liveReadFailed) Error = null;
        }
        liveReadFailed = false;
    }

    private void SetFailure(Exception exception)
    {
        snapshot = null;
        liveReadFailed = true;
        Error = IsUnsaved
            ? $"Unsaved: account preference unavailable. Refresh to retry. {exception.Message}"
            : $"Account preference unavailable. Refresh to retry. {exception.Message}";
    }

    private void Apply(UserProfileSnapshot saved)
    {
        snapshot = saved;
        instanceId = BrowserProfileSnapshots.Instance(saved);
        Value = saved.Profile.GetProperty("settings").TryGetProperty("hideOfflineApps", out var value) && value.GetBoolean();
    }

    private async Task<UserProfileSnapshot?> ReadAsync(ClaimsPrincipal user, int operation) =>
        snapshots is null
            ? await profiles.GetAsync(user)
            : await snapshots.ReadAsync(profiles, this, user, () => Current(operation));

    private bool Current(int operation) => operation == Volatile.Read(ref revision);

    private void Notify() => Changed?.Invoke();

    private static bool IsExpectedFailure(Exception exception) =>
        BrowserProfileSnapshots.IsProfileFailure(exception) || exception is JSException;
}
