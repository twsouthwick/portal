using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalFortress.Core;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Circuit-scoped view of the signed-in account's personal sites with create, edit, and delete through the profile service.
/// </summary>
public sealed class BrowserPersonalSites : IDisposable
{
    private readonly UserProfileService profiles;
    private readonly BrowserProfileSnapshots snapshots;
    private readonly ILogger<BrowserPersonalSites> logger;
    private ClaimsPrincipal? principal;
    private UserProfileSnapshot? snapshot;
    private int revision;

    public BrowserPersonalSites(UserProfileService profiles, BrowserProfileSnapshots snapshots, ILogger<BrowserPersonalSites> logger)
    {
        this.profiles = profiles;
        this.snapshots = snapshots;
        this.logger = logger;
        snapshots.Saved += Adopt;
    }

    public event Action? Changed;

    public IReadOnlyList<SiteInfo> Sites { get; private set; } = [];
    public bool IsLoaded => snapshot is not null;
    public bool IsBusy { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyDictionary<string, string> FieldErrors { get; private set; } = new Dictionary<string, string>();
    public PersonalSiteDraft? Draft { get; private set; }
    public string? EditingId { get; private set; }
    public string? PendingDeleteId { get; private set; }

    // @spec UX-029
    public void Clear()
    {
        revision++;
        principal = null;
        snapshot = null;
        Sites = [];
        IsBusy = false;
        Error = null;
        ResetDraft();
        PendingDeleteId = null;
        Notify();
    }

    // @spec UX-027 UX-029 SITE-040
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        if (BrowserProfileSnapshots.Account(user) is null)
        {
            Clear();
            return;
        }
        if (!BrowserProfileSnapshots.SameAccount(principal, user)) Clear();
        var operation = ++revision;
        principal = user;
        IsBusy = true;
        Error = null;
        Notify();
        try
        {
            var loaded = await profiles.GetAsync(user);
            if (operation != revision) return;
            Apply(loaded);
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return;
            logger.LogWarning(ex, "Personal sites loading failed");
            snapshot = null;
            Sites = [];
            Error = $"Personal sites unavailable. Refresh to retry. {ex.Message}";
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

    public void BeginAdd()
    {
        if (!IsLoaded) return;
        PendingDeleteId = null;
        EditingId = null;
        Draft = new PersonalSiteDraft();
        FieldErrors = new Dictionary<string, string>();
        Error = null;
        Notify();
    }

    public void BeginEdit(string id)
    {
        if (snapshot is null || !snapshot.Profile.GetProperty("sites").TryGetProperty(id, out var site)) return;
        PendingDeleteId = null;
        EditingId = id;
        Draft = PersonalSiteDraft.From(site);
        FieldErrors = new Dictionary<string, string>();
        Error = null;
        Notify();
    }

    public void CancelEdit()
    {
        ResetDraft();
        Error = null;
        Notify();
    }

    // @spec UX-025 UX-029 SITE-043
    public async Task<bool> SaveAsync()
    {
        if (Draft is null || IsBusy || snapshot is null || principal is null) return false;
        FieldErrors = Draft.Validate();
        if (FieldErrors.Count > 0)
        {
            Notify();
            return false;
        }
        var id = EditingId;
        var draft = Draft;
        return await WriteAsync(async (user, tag) => id is null
            ? (await profiles.CreateSiteAsync(user, tag, draft.ToCreate())).Snapshot
            : await profiles.PatchAsync(user, tag, draft.ToPatch(id)),
            onSaved: ResetDraft,
            onMissing: () => EditingId = null,
            failure: "Personal site was not saved");
    }

    public void RequestDelete(string id)
    {
        if (Sites.All(site => site.Id != id)) return;
        PendingDeleteId = id;
        Error = null;
        Notify();
    }

    public void CancelDelete()
    {
        PendingDeleteId = null;
        Notify();
    }

    // @spec UX-029
    public async Task<bool> DeleteAsync()
    {
        if (PendingDeleteId is not { } id || IsBusy || snapshot is null || principal is null) return false;
        return await WriteAsync((user, tag) => profiles.PatchAsync(user, tag,
                JsonSerializer.SerializeToElement(new JsonObject { ["sites"] = new JsonObject { [id] = null } }, WebJsonContext.Default.JsonObject)),
            onSaved: () =>
            {
                PendingDeleteId = null;
                if (EditingId == id) ResetDraft();
            },
            onMissing: () => PendingDeleteId = null,
            failure: "Personal site was not deleted");
    }

    public void Dispose() => snapshots.Saved -= Adopt;

    private async Task<bool> WriteAsync(
        Func<ClaimsPrincipal, string, Task<UserProfileSnapshot>> write, Action onSaved, Action onMissing, string failure)
    {
        var operation = ++revision;
        var user = principal!;
        Error = null;
        IsBusy = true;
        Notify();
        try
        {
            var saved = await write(user, snapshot!.ETag);
            if (operation != revision) return false;
            Apply(saved);
            onSaved();
            snapshots.Publish(this, user, saved);
            return true;
        }
        catch (UserProfileRequestException ex) when (ex.StatusCode is 412 or 404)
        {
            if (operation != revision) return false;
            logger.LogWarning(ex, "Personal site write conflicted");
            if (ex.StatusCode == 404) onMissing();
            Error = ex.StatusCode == 404
                ? $"{failure}: the site was removed in another session. Your entry is kept; save again to add it as a new site."
                : $"{failure}: your sites changed in another session. The list was refreshed; review and save again.";
            try
            {
                var latest = await profiles.GetAsync(user);
                if (operation == revision) Apply(latest);
            }
            catch (Exception refreshError) when (IsExpectedFailure(refreshError))
            {
                if (operation != revision) return false;
                logger.LogWarning(refreshError, "Personal sites conflict refresh failed");
                snapshot = null;
                Sites = [];
                Error = $"{failure}: personal sites unavailable. Refresh before retrying.";
            }
            return false;
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (operation != revision) return false;
            logger.LogWarning(ex, "Personal site write failed");
            Error = ex is UserProfileRequestException { StatusCode: 400 or 413 }
                ? $"{failure}: {ex.Message}"
                : $"{failure}: personal sites unavailable. {ex.Message}";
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

    private void Adopt(object sender, ClaimsPrincipal user, UserProfileSnapshot saved)
    {
        if (ReferenceEquals(sender, this) || IsBusy || snapshot is null || !BrowserProfileSnapshots.SameAccount(principal, user)) return;
        if (!Unchanged(EditingId, snapshot, saved) || !Unchanged(PendingDeleteId, snapshot, saved)) return;
        Apply(saved);
        Notify();
    }

    // A pending edit or delete keeps its ETag when its site changed elsewhere, so the write conflicts instead of overwriting.
    private static bool Unchanged(string? id, UserProfileSnapshot current, UserProfileSnapshot saved) =>
        id is null || (Site(current, id) is { } before && Site(saved, id) is { } after && before.GetRawText() == after.GetRawText());

    private static JsonElement? Site(UserProfileSnapshot profile, string id) =>
        profile.Profile.TryGetProperty("sites", out var sites) && sites.ValueKind == JsonValueKind.Object
            && sites.TryGetProperty(id, out var site) ? site : null;

    private void Apply(UserProfileSnapshot loaded)
    {
        snapshot = loaded;
        var sites = loaded.Profile.TryGetProperty("sites", out var value) && value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject()
            : default;
        Sites = [.. sites.Select(Project)
            .OrderBy(site => site.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(site => site.Id, StringComparer.Ordinal)];
    }

    // @spec SITE-040
    private static SiteInfo Project(JsonProperty entry)
    {
        var draft = PersonalSiteDraft.From(entry.Value);
        return new SiteInfo
        {
            Id = entry.Name,
            Source = SiteSource.Personal,
            Name = draft.Name,
            Url = draft.Url,
            Description = draft.Description,
            Icon = draft.Icon.Length > 0 ? draft.Icon : "bi bi-globe",
            Categories = PersonalSiteDraft.CategoriesOf(entry.Value),
            IsAvailable = true
        };
    }

    private void ResetDraft()
    {
        Draft = null;
        EditingId = null;
        FieldErrors = new Dictionary<string, string>();
    }

    private void Notify() => Changed?.Invoke();

    private static bool IsExpectedFailure(Exception exception) =>
        exception is UserProfileRequestException or UserProfileUnavailableException or UserProfileDataException;
}
