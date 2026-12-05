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
    private int revision;

    public BrowserOfflinePreference(UserProfileService profiles, IPreferenceMigrationStorage storage,
        ILogger<BrowserOfflinePreference> logger, BrowserProfileSnapshots? snapshots = null)
    {
        this.profiles = profiles;
        this.storage = storage;
        this.logger = logger;
        this.snapshots = snapshots;
        if (snapshots is not null) snapshots.Saved += Adopt;
    }

    public bool Value { get; private set; }
    public bool IsLoaded => snapshot is not null;
    public bool IsBusy { get; private set; }
    public bool IsUnsaved { get; private set; }
    public string? Error { get; private set; }
    public string? MigrationError { get; private set; }

    // @spec UX-028
    public void Clear()
    {
        revision++;
        principal = null;
        snapshot = null;
        Value = false;
        IsBusy = false;
        IsUnsaved = false;
        Error = null;
        MigrationError = null;
    }

    // @spec UX-024 UX-028
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        Clear();
        var operation = revision;
        principal = user;
        IsBusy = true;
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
                if (operation != revision) return;
                logger.LogWarning(ex, "Hide offline apps legacy migration abandonment failed");
                MigrationError = $"Legacy preference migration could not finish. Refresh to retry. {ex.Message}";
            }
            if (operation != revision) return;
        }
        try
        {
            var loaded = await profiles.GetAsync(user);
            if (operation != revision) return;
            Apply(loaded);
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
                if (operation != revision || migration is null) return;
                var request = JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["idempotencyId"] = migration.Id, ["hideOfflineApps"] = migration.Value
                }, WebJsonContext.Default.JsonObject);
                UserProfileMigration result;
                try
                {
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                catch (UserProfileRequestException ex) when (ex.StatusCode == 412)
                {
                    loaded = await profiles.GetAsync(user);
                    if (operation != revision) return;
                    Apply(loaded);
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                if (operation != revision) return;
                Apply(result.Snapshot);
                snapshots?.Publish(this, user, result.Snapshot);
                await storage.CompleteAsync(migration.Id);
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                if (operation != revision) return;
                logger.LogWarning(ex, "Hide offline apps legacy migration failed");
                MigrationError = $"Legacy preference migration could not finish. Refresh to retry. {ex.Message}";
                if (ex is UserProfileUnavailableException)
                {
                    snapshot = null;
                    Error = $"Account preference unavailable. Refresh to retry. {ex.Message}";
                }
            }
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Account preference loading failed");
            Error = $"Account preference unavailable. Refresh to retry. {ex.Message}";
        }
        finally
        {
            if (operation == revision) IsBusy = false;
        }
    }

    // @spec UX-028
    public async Task SaveAsync(bool value)
    {
        if (IsBusy || snapshot is null || principal is null) return;
        var operation = revision;
        var user = principal;
        var tag = snapshot.ETag;
        Value = value;
        IsUnsaved = true;
        Error = null;
        IsBusy = true;
        try
        {
            var saved = await profiles.PatchAsync(user, tag,
                HideOfflineAppsPatch(value));
            if (operation != revision) return;
            Apply(saved);
            IsUnsaved = false;
            snapshots?.Publish(this, user, saved);
        }
        catch (UserProfileRequestException ex) when (ex.StatusCode == 412)
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Account preference save was stale");
            Error = "Unsaved: the profile changed in another session. Retry save or refresh to use the server preference.";
            try
            {
                var latest = await profiles.GetAsync(user);
                if (operation == revision) snapshot = latest;
            }
            catch (Exception refreshError) when (IsExpectedFailure(refreshError))
            {
                if (operation != revision) return;
                logger.LogWarning(refreshError, "Account preference conflict refresh failed");
                snapshot = null;
                Error = "Unsaved: the profile changed and could not be refreshed. Refresh before retrying.";
            }
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Account preference save failed");
            if (ex is UserProfileUnavailableException) snapshot = null;
            Error = snapshot is null
                ? $"Unsaved: account preference unavailable. Refresh before retrying. {ex.Message}"
                : $"Unsaved: account preference could not be saved. {ex.Message}";
        }
        finally
        {
            if (operation == revision) IsBusy = false;
        }
    }

    internal static JsonElement HideOfflineAppsPatch(bool value) => JsonSerializer.SerializeToElement(
        new JsonObject { ["settings"] = new JsonObject { ["hideOfflineApps"] = value } },
        WebJsonContext.Default.JsonObject);

    private static string Hash(JsonObject value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, WebJsonContext.Default.JsonObject)));

    public void Dispose()
    {
        if (snapshots is not null) snapshots.Saved -= Adopt;
    }

    // @spec UX-029
    private void Adopt(object sender, ClaimsPrincipal user, UserProfileSnapshot saved)
    {
        if (ReferenceEquals(sender, this) || IsBusy || IsUnsaved || snapshot is null
            || !BrowserProfileSnapshots.SameAccount(principal, user)) return;
        Apply(saved);
    }

    private void Apply(UserProfileSnapshot saved)
    {
        snapshot = saved;
        Value = saved.Profile.GetProperty("settings").TryGetProperty("hideOfflineApps", out var value) && value.GetBoolean();
    }

    private static bool IsExpectedFailure(Exception exception) =>
        exception is UserProfileRequestException or UserProfileUnavailableException or UserProfileDataException
            or JSException;
}
