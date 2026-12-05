using System.Security.Claims;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Coordinates accepted profile snapshots between the models of one circuit.
/// </summary>
public sealed class BrowserProfileSnapshots
{
    private readonly Lock gate = new();
    private long revision;
    private string? account;
    private string? instance;
    private string? etag;
    private bool scopeSet;
    private string? scopeAccount;
    private string? scopeInstance;

    public event Action<object, ClaimsPrincipal, UserProfileSnapshot>? Saved;
    public event Action<object, ClaimsPrincipal, Exception>? ReadFailed;
    public event Action? ProfileChanged;
    public event Action? MonitoringChanged;

    public bool MonitoringUnavailable { get; private set; }
    internal long Revision => Interlocked.Read(ref revision);

    // @spec UX-029 UX-031 UX-034
    public void Publish(object sender, ClaimsPrincipal user, UserProfileSnapshot snapshot) =>
        _ = Accept(null, sender, user, snapshot);

    // @spec UX-031 UX-034 AUTH-040
    internal async Task<UserProfileSnapshot?> CompleteWriteAsync(
        UserProfileService profiles, object sender, ClaimsPrincipal user, UserProfileSnapshot saved,
        long before, Func<bool> isCurrent)
    {
        if (!isCurrent()) return null;
        var accepted = Accept(before, sender, user, saved);
        if (accepted == Acceptance.Accepted) return saved;
        if (accepted == Acceptance.OtherScope) return null;
        return await ReadAsync(profiles, sender, user, isCurrent);
    }

    internal async Task<UserProfileSnapshot?> ReadAsync(
        UserProfileService profiles, object sender, ClaimsPrincipal user, Func<bool> isCurrent,
        CancellationToken cancellationToken = default)
    {
        while (isCurrent() && !cancellationToken.IsCancellationRequested)
        {
            var before = Revision;
            UserProfileSnapshot snapshot;
            try
            {
                snapshot = await profiles.GetAsync(user, cancellationToken);
            }
            catch (Exception exception) when (IsProfileFailure(exception) && isCurrent() && before != Revision)
            {
                continue;
            }

            if (!isCurrent() || cancellationToken.IsCancellationRequested) return null;
            var accepted = Accept(before, sender, user, snapshot);
            if (accepted == Acceptance.Accepted) return snapshot;
            if (accepted == Acceptance.OtherScope) return null;
        }
        return null;
    }

    internal void ReportFailure(object sender, ClaimsPrincipal user, string? instanceId, Exception exception)
    {
        lock (gate)
        {
            if (scopeSet && (scopeAccount != Account(user) || scopeInstance != instanceId)) return;
            revision++;
        }
        ReadFailed?.Invoke(sender, user, exception);
        ProfileChanged?.Invoke();
    }

    internal void SetScope(ClaimsPrincipal user, string? instanceId)
    {
        lock (gate)
        {
            var nextAccount = Account(user);
            if (scopeSet && scopeAccount == nextAccount && scopeInstance == instanceId) return;
            revision++;
            scopeSet = true;
            scopeAccount = nextAccount;
            scopeInstance = instanceId;
            account = instance = etag = null;
        }
    }

    internal void SetMonitoringUnavailable(bool unavailable)
    {
        if (MonitoringUnavailable == unavailable) return;
        MonitoringUnavailable = unavailable;
        MonitoringChanged?.Invoke();
    }

    internal void Reset()
    {
        lock (gate)
        {
            revision++;
            account = instance = etag = null;
            scopeSet = false;
            scopeAccount = scopeInstance = null;
        }
        ProfileChanged?.Invoke();
    }

    private Acceptance Accept(long? expectedRevision, object sender, ClaimsPrincipal user, UserProfileSnapshot snapshot)
    {
        bool changed;
        lock (gate)
        {
            var nextAccount = Account(user);
            var nextInstance = Instance(snapshot);
            if (scopeSet && (scopeAccount != nextAccount || scopeInstance != nextInstance))
                return Acceptance.OtherScope;
            if (expectedRevision is { } expected && revision != expected) return Acceptance.Overtaken;
            revision++;
            changed = account != nextAccount || instance != nextInstance || etag != snapshot.ETag;
            account = nextAccount;
            instance = nextInstance;
            etag = snapshot.ETag;
        }
        Saved?.Invoke(sender, user, snapshot);
        if (changed) ProfileChanged?.Invoke();
        return Acceptance.Accepted;
    }

    private enum Acceptance { Accepted, Overtaken, OtherScope }

    internal static string? Instance(UserProfileSnapshot snapshot) =>
        snapshot.Profile.GetProperty("instanceId").GetString();

    internal static bool IsProfileFailure(Exception exception) =>
        exception is UserProfileRequestException or UserProfileUnavailableException or UserProfileDataException;

    internal static string? Account(ClaimsPrincipal user)
    {
        var authenticated = user.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        var issuers = authenticated.SelectMany(identity => identity.FindAll("iss")).ToArray();
        var subjects = authenticated.SelectMany(identity => identity.FindAll("sub")).ToArray();
        if (issuers.Length != 1 || subjects.Length != 1) return null;
        var issuer = issuers[0].Value;
        var subject = subjects[0].Value;
        return $"{issuer.Length}:{issuer}{subject.Length}:{subject}";
    }

    internal static bool SameAccount(ClaimsPrincipal? first, ClaimsPrincipal second) =>
        first is not null && Account(first) is { } account && account == Account(second);
}
