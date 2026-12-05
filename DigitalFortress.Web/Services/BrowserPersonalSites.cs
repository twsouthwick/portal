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
    private string? instanceId;
    private string? draftETag;
    private string? deleteETag;
    private UserProfileSnapshot? pendingSnapshot;
    private Exception? pendingFailure;
    private long pendingRevision;
    private bool liveReadFailed;
    private int revision;

    public BrowserPersonalSites(UserProfileService profiles, BrowserProfileSnapshots snapshots, ILogger<BrowserPersonalSites> logger)
    {
        this.profiles = profiles;
        this.snapshots = snapshots;
        this.logger = logger;
        snapshots.Saved += Adopt;
        snapshots.ReadFailed += OnReadFailed;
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

    // @spec UX-029 UX-032
    public void Clear()
    {
        InvalidatePending();
        principal = null;
        snapshot = null;
        instanceId = null;
        Sites = [];
        IsBusy = false;
        Error = null;
        ResetDraft();
        PendingDeleteId = null;
        deleteETag = null;
        pendingSnapshot = null;
        pendingFailure = null;
        liveReadFailed = false;
        Notify();
    }

    public void InvalidatePending() => Interlocked.Increment(ref revision);

    // @spec UX-027 UX-029 UX-031 UX-032 SITE-040
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        if (BrowserProfileSnapshots.Account(user) is null)
        {
            Clear();
            return;
        }
        if (!BrowserProfileSnapshots.SameAccount(principal, user)) Clear();
        var operation = Interlocked.Increment(ref revision);
        principal = user;
        IsBusy = true;
        Error = null;
        Notify();
        try
        {
            var loaded = await snapshots.ReadAsync(profiles, this, user, () => Current(operation));
            if (!Current(operation) || loaded is null) return;
            Apply(loaded, reconcile: true);
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (!Current(operation)) return;
            logger.LogWarning(ex, "Personal sites loading failed");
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

    public void BeginAdd()
    {
        if (!IsLoaded) return;
        PendingDeleteId = null;
        EditingId = null;
        Draft = new PersonalSiteDraft();
        draftETag = snapshot!.ETag;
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
        draftETag = snapshot.ETag;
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

    // @spec UX-025 UX-029 UX-033 SITE-043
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
            draftETag ?? snapshot.ETag,
            onSaved: ResetDraft,
            onMissing: () => EditingId = null,
            onConflict: latest => draftETag = latest.ETag,
            failure: "Personal site was not saved");
    }

    public void RequestDelete(string id)
    {
        if (Sites.All(site => site.Id != id)) return;
        PendingDeleteId = id;
        deleteETag = snapshot!.ETag;
        Error = null;
        Notify();
    }

    public void CancelDelete()
    {
        PendingDeleteId = null;
        deleteETag = null;
        Notify();
    }

    // @spec UX-029 UX-033
    public async Task<bool> DeleteAsync()
    {
        if (PendingDeleteId is not { } id || IsBusy || snapshot is null || principal is null) return false;
        return await WriteAsync((user, tag) => profiles.PatchAsync(user, tag,
                JsonSerializer.SerializeToElement(new JsonObject { ["sites"] = new JsonObject { [id] = null } }, WebJsonContext.Default.JsonObject)),
            deleteETag ?? snapshot.ETag,
            onSaved: () =>
            {
                PendingDeleteId = null;
                deleteETag = null;
                if (EditingId == id) ResetDraft();
            },
            onMissing: () => PendingDeleteId = null,
            onConflict: latest => deleteETag = latest.ETag,
            failure: "Personal site was not deleted");
    }

    public void Dispose()
    {
        InvalidatePending();
        snapshots.Saved -= Adopt;
        snapshots.ReadFailed -= OnReadFailed;
    }

    private async Task<bool> WriteAsync(
        Func<ClaimsPrincipal, string, Task<UserProfileSnapshot>> write, string tag,
        Action onSaved, Action onMissing, Action<UserProfileSnapshot> onConflict, string failure)
    {
        var operation = Interlocked.Increment(ref revision);
        var user = principal!;
        Error = null;
        IsBusy = true;
        Notify();
        var beforeWrite = snapshots.Revision;
        var committed = false;
        try
        {
            var saved = await write(user, tag);
            committed = true;
            if (!Current(operation)) return false;
            var latest = await snapshots.CompleteWriteAsync(profiles, this, user, saved,
                beforeWrite, () => Current(operation));
            if (!Current(operation) || latest is null) return false;
            onSaved();
            Apply(latest, reconcile: true);
            return true;
        }
        catch (UserProfileRequestException ex) when (!committed && ex.StatusCode is 412 or 404)
        {
            if (!Current(operation)) return false;
            logger.LogWarning(ex, "Personal site write conflicted");
            if (ex.StatusCode == 404) onMissing();
            Error = ex.StatusCode == 404
                ? $"{failure}: the site was removed in another session. Your entry is kept; save again to add it as a new site."
                : $"{failure}: your sites changed in another session. The list was refreshed; review and save again.";
            try
            {
                var latest = await snapshots.ReadAsync(profiles, this, user, () => Current(operation));
                if (Current(operation) && latest is not null)
                {
                    Apply(latest, reconcile: true);
                    onConflict(latest);
                }
            }
            catch (Exception refreshError) when (IsExpectedFailure(refreshError))
            {
                if (!Current(operation)) return false;
                logger.LogWarning(refreshError, "Personal sites conflict refresh failed");
                SetFailure(refreshError);
                Error = $"{failure}: personal sites unavailable. Refresh before retrying.";
            }
            return false;
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (!Current(operation)) return false;
            if (committed)
            {
                logger.LogWarning(ex, "Personal site changed but the latest profile could not be refreshed");
                onSaved();
                SetFailure(ex);
                Error = $"Your change was saved, but personal sites could not be refreshed. Refresh to reload. {ex.Message}";
                snapshots.ReportFailure(this, user, profiles.InstanceId, ex);
                return true;
            }
            logger.LogWarning(ex, "Personal site write failed");
            Error = ex is UserProfileRequestException { StatusCode: 400 or 413 }
                ? $"{failure}: {ex.Message}"
                : $"{failure}: personal sites unavailable. {ex.Message}";
            return false;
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
            pendingRevision = snapshots.Revision;
            return;
        }
        Apply(saved, reconcile: true);
        Notify();
    }

    private void OnReadFailed(object sender, ClaimsPrincipal user, Exception exception)
    {
        if (ReferenceEquals(sender, this) || !BrowserProfileSnapshots.SameAccount(principal, user)) return;
        if (IsBusy)
        {
            pendingSnapshot = null;
            pendingFailure = exception;
            pendingRevision = snapshots.Revision;
            return;
        }
        SetFailure(exception);
        Notify();
    }

    private void ApplyPending()
    {
        if (pendingRevision == snapshots.Revision)
        {
            if (pendingSnapshot is { } saved) Apply(saved, reconcile: true);
            if (pendingFailure is { } failure) SetFailure(failure);
        }
        pendingSnapshot = null;
        pendingFailure = null;
    }

    private void SetFailure(Exception exception)
    {
        snapshot = null;
        Sites = [];
        liveReadFailed = true;
        Error = $"Personal sites unavailable. Refresh to retry. {exception.Message}";
    }

    private void Apply(UserProfileSnapshot loaded, bool reconcile = false)
    {
        snapshot = loaded;
        instanceId = BrowserProfileSnapshots.Instance(loaded);
        if (liveReadFailed) Error = null;
        liveReadFailed = false;
        var sites = loaded.Profile.TryGetProperty("sites", out var value) && value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject()
            : default;
        Sites = [.. sites.Select(Project)
            .OrderBy(site => site.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(site => site.Id, StringComparer.Ordinal)];
        if (!reconcile) return;
        if (EditingId is { } editing && Sites.All(site => site.Id != editing))
        {
            EditingId = null;
            Error = "This personal site was removed in another session. Your entry is kept; save again to add it as a new site.";
        }
        if (PendingDeleteId is { } deleting && Sites.All(site => site.Id != deleting))
        {
            PendingDeleteId = null;
            deleteETag = null;
            Error ??= "This personal site was already removed in another session.";
        }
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
        draftETag = null;
        FieldErrors = new Dictionary<string, string>();
    }

    private void Notify() => Changed?.Invoke();

    private bool Current(int operation) => operation == Volatile.Read(ref revision);

    private static bool IsExpectedFailure(Exception exception) =>
        BrowserProfileSnapshots.IsProfileFailure(exception);
}
