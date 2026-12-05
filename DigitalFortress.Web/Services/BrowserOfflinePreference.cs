using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DigitalFortress.Web.Browser;
using Microsoft.JSInterop;

namespace DigitalFortress.Web.Services;

public sealed class BrowserOfflinePreference(
    UserProfileService profiles, IPreferenceMigrationStorage storage, ILogger<BrowserOfflinePreference> logger)
{
    private ClaimsPrincipal? principal;
    private UserProfileSnapshot? snapshot;
    private int revision;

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
        try
        {
            var loaded = await profiles.GetAsync(user);
            if (operation != revision) return;
            Apply(loaded);
            try
            {
                var authenticated = user.Identities.Where(identity => identity.IsAuthenticated).ToArray();
                var scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Instance = loaded.Profile.GetProperty("instanceId").GetString(),
                    Issuer = authenticated.SelectMany(identity => identity.FindAll("iss")).Single().Value,
                    Subject = authenticated.SelectMany(identity => identity.FindAll("sub")).Single().Value
                })));
                var migration = await storage.ClaimAsync(scope);
                if (operation != revision || migration is null) return;
                var request = JsonSerializer.SerializeToElement(new
                {
                    idempotencyId = migration.Id, hideOfflineApps = migration.Value
                });
                UserProfileMigration result;
                try
                {
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                catch (UserProfileRequestException ex) when (ex.StatusCode == 412)
                {
                    loaded = await profiles.GetAsync(user);
                    if (operation != revision) return;
                    result = await profiles.MigrateHideOfflineAppsAsync(user, loaded.ETag, request);
                }
                if (operation != revision) return;
                Apply(result.Snapshot);
                await storage.CompleteAsync(migration.Id);
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                if (operation != revision) return;
                logger.LogWarning(ex, "Hide offline apps legacy migration failed");
                MigrationError = $"Legacy preference migration could not finish. Refresh to retry. {ex.Message}";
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
                JsonSerializer.SerializeToElement(new { settings = new { hideOfflineApps = value } }));
            if (operation != revision) return;
            Apply(saved);
            IsUnsaved = false;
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

    private void Apply(UserProfileSnapshot saved)
    {
        snapshot = saved;
        Value = saved.Profile.GetProperty("settings").TryGetProperty("hideOfflineApps", out var value) && value.GetBoolean();
    }

    private static bool IsExpectedFailure(Exception exception) =>
        exception is UserProfileRequestException or UserProfileUnavailableException or UserProfileDataException
            or JSException;
}
