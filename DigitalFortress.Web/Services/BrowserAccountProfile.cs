using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DigitalFortress.Web.Browser;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace DigitalFortress.Web.Services;

public sealed class BrowserAccountProfile(
    UserProfileService profiles, IPreferenceMigrationStorage storage, ILogger<BrowserAccountProfile> logger) : IDisposable
{
    private const string UnavailableWrite = "Not saved: account profile unavailable. Refresh before retrying.";

    private ClaimsPrincipal? principal;
    private AuthenticationStateProvider? authentication;
    private string? account;
    private bool loadStarted;
    private int authRevision;
    private UserProfileSnapshot? snapshot;
    private int revision;

    public bool Value { get; private set; }
    public bool IsLoaded => snapshot is not null;
    public bool IsBusy { get; private set; }
    public bool IsUnsaved { get; private set; }
    public string? Error { get; private set; }
    public string? MigrationError { get; private set; }
    public IReadOnlyList<PersonalSiteInfo> PersonalSites { get; private set; } = [];
    public string? SiteError { get; private set; }

    /// <summary>Changes whenever the profile is cleared for another (or no) account.</summary>
    public int AccountRevision { get; private set; }

    /// <summary>Raised after any observable state change.</summary>
    public event Action? Changed;

    // @spec UX-028 UX-033
    public void Clear()
    {
        Reset();
        account = null;
        AccountRevision++;
        Notify();
    }

    private void Reset()
    {
        revision++;
        principal = null;
        SetSnapshot(null);
        Value = false;
        IsBusy = false;
        IsUnsaved = false;
        Error = null;
        MigrationError = null;
        SiteError = null;
    }

    // @spec UX-024 UX-028 UX-033
    public void Attach(AuthenticationStateProvider provider)
    {
        if (authentication is not null) return;
        authentication = provider;
        provider.AuthenticationStateChanged += OnAuthenticationChanged;
    }

    public Task EnsureLoadedAsync()
    {
        if (loadStarted || authentication is null) return Task.CompletedTask;
        return ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        if (authentication is null) return;
        loadStarted = true;
        var current = ++authRevision;
        var state = await authentication.GetAuthenticationStateAsync();
        if (current != authRevision) return;
        await RefreshAsync(state.User);
    }

    private async void OnAuthenticationChanged(Task<AuthenticationState> state)
    {
        var current = ++authRevision;
        Clear();
        try
        {
            var user = (await state).User;
            if (current != authRevision) return;
            await RefreshAsync(user);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Account profile refresh after an identity change failed");
        }
    }

    public void Dispose()
    {
        authRevision++;
        if (authentication is not null) authentication.AuthenticationStateChanged -= OnAuthenticationChanged;
        authentication = null;
        Reset();
    }

    // @spec UX-024 UX-028 UX-033
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        var key = AccountKey(user);
        if (key != account)
        {
            account = key;
            AccountRevision++;
        }
        Reset();
        var operation = revision;
        principal = user;
        IsBusy = true;
        Notify();
        try
        {
            await RefreshCoreAsync(user, operation);
        }
        finally
        {
            if (operation == revision) Notify();
        }
    }

    private async Task RefreshCoreAsync(ClaimsPrincipal user, int operation)
    {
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
            logger.LogWarning(ex, "Account profile loading failed");
            Error = $"Account profile unavailable: Hide offline apps and personal sites cannot load. Refresh to retry. {ex.Message}";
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
        Notify();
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
                if (operation == revision) SetSnapshot(latest);
            }
            catch (Exception refreshError) when (IsExpectedFailure(refreshError))
            {
                if (operation != revision) return;
                logger.LogWarning(refreshError, "Account preference conflict refresh failed");
                SetSnapshot(null);
                Error = "Unsaved: the profile changed and could not be refreshed. Refresh before retrying.";
            }
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Account preference save failed");
            if (ex is UserProfileUnavailableException) SetSnapshot(null);
            Error = snapshot is null
                ? $"Unsaved: account preference unavailable. Refresh before retrying. {ex.Message}"
                : $"Unsaved: account preference could not be saved. {ex.Message}";
        }
        finally
        {
            if (operation == revision)
            {
                IsBusy = false;
                Notify();
            }
        }
    }

    // @spec UX-030 UX-031
    public Task<bool> CreateSiteAsync(PersonalSiteDraft draft) =>
        WriteSiteAsync(async (user, tag) =>
            (await profiles.CreateSiteAsync(user, tag, draft.ToCreateRequest())).Snapshot);

    // @spec UX-030 UX-031
    public Task<bool> UpdateSiteAsync(string id, PersonalSiteDraft draft) =>
        WriteSiteAsync((user, tag) => profiles.PatchAsync(user, tag, draft.ToMergePatch(id)));

    // @spec UX-030 UX-031
    public Task<bool> DeleteSiteAsync(string id) =>
        WriteSiteAsync((user, tag) => profiles.PatchAsync(user, tag,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["sites"] = new Dictionary<string, object?> { [id] = null }
            })));

    private async Task<bool> WriteSiteAsync(Func<ClaimsPrincipal, string, Task<UserProfileSnapshot>> write)
    {
        if (snapshot is null || principal is null)
        {
            SiteError = UnavailableWrite;
            Notify();
            return false;
        }
        if (IsBusy)
        {
            SiteError = "Not saved: another account profile change is in progress. Try again.";
            Notify();
            return false;
        }
        var operation = revision;
        var user = principal;
        SiteError = null;
        IsBusy = true;
        Notify();
        try
        {
            var saved = await write(user, snapshot.ETag);
            if (operation != revision) return false;
            Apply(saved);
            return true;
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return false;
            logger.LogWarning(ex, "Personal site change failed");
            switch (ex)
            {
                case UserProfileRequestException { StatusCode: 412 }:
                    SiteError = "Not saved: your sites changed in another session. The latest sites are shown; review them and submit again.";
                    await RefetchAsync(user, operation);
                    break;
                case UserProfileRequestException { StatusCode: 404 }:
                    SiteError = "Not saved: the site no longer exists. The latest sites are shown.";
                    await RefetchAsync(user, operation);
                    break;
                case UserProfileRequestException { StatusCode: 401 or 403 }:
                    SiteError = $"Not saved: you are not authorized to change personal sites. Sign in again. {ex.Message}";
                    break;
                case UserProfileRequestException { StatusCode: 413 }:
                    SiteError = $"Not saved: the account profile is too large. Remove sites or shorten fields. {ex.Message}";
                    break;
                case UserProfileRequestException:
                    SiteError = $"Not saved: {ex.Message}";
                    break;
                case UserProfileUnavailableException:
                    SetSnapshot(null);
                    SiteError = $"Not saved: account profile unavailable. Refresh before retrying. {ex.Message}";
                    break;
                default:
                    SiteError = $"Not saved: {ex.Message}";
                    break;
            }
            return false;
        }
        finally
        {
            if (operation == revision)
            {
                IsBusy = false;
                Notify();
            }
        }
    }

    private async Task RefetchAsync(ClaimsPrincipal user, int operation)
    {
        try
        {
            var latest = await profiles.GetAsync(user);
            if (operation == revision) Apply(latest);
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Personal site refresh after a failed change failed");
            SetSnapshot(null);
            SiteError += " The latest sites could not be loaded; refresh before retrying.";
        }
    }

    private void Apply(UserProfileSnapshot saved)
    {
        SetSnapshot(saved);
        Value = saved.Profile.GetProperty("settings").TryGetProperty("hideOfflineApps", out var value) && value.GetBoolean();
    }

    private void SetSnapshot(UserProfileSnapshot? saved)
    {
        snapshot = saved;
        PersonalSites = saved is null ? [] : [.. saved.Profile.GetProperty("sites").EnumerateObject()
            .Select(site => ToSite(site.Name, site.Value))
            .OrderBy(site => site.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(site => site.Id, StringComparer.Ordinal)];
    }

    // @spec UX-032
    private static PersonalSiteInfo ToSite(string id, JsonElement site) => new()
    {
        Id = id,
        Name = site.GetProperty("name").GetString()!,
        Url = site.GetProperty("url").GetString()!,
        Description = site.TryGetProperty("description", out var description) ? description.GetString()! : string.Empty,
        Icon = site.TryGetProperty("icon", out var icon) ? icon.GetString()! : "bi bi-globe",
        Categories = site.TryGetProperty("categories", out var categories)
            ? [.. categories.EnumerateArray().Select(category => category.GetString()!)]
            : []
    };

    private static string? AccountKey(ClaimsPrincipal user)
    {
        var authenticated = user.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        if (authenticated.Length == 0) return null;
        var issuer = authenticated.SelectMany(identity => identity.FindAll("iss")).Select(claim => claim.Value);
        var subject = authenticated.SelectMany(identity => identity.FindAll("sub")).Select(claim => claim.Value);
        return JsonSerializer.Serialize(new { Issuer = issuer, Subject = subject });
    }

    private void Notify() => Changed?.Invoke();

    private static bool IsExpectedFailure(Exception exception) =>
        exception is UserProfileRequestException or UserProfileUnavailableException or UserProfileDataException
            or JSException;
}
