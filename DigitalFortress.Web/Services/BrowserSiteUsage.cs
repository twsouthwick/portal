using System.Security.Claims;
using DigitalFortress.Core;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Circuit-scoped Most Used counts: records launches without blocking them and synchronizes
/// batched increments to the signed-in account.
/// </summary>
public sealed class BrowserSiteUsage : IAsyncDisposable
{
    internal static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisposeFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly UserSiteUsageService service;
    private readonly ILogger<BrowserSiteUsage> logger;
    private readonly TimeProvider time;
    private readonly object gate = new();
    // Serializes storage reads and writes so an older response cannot overwrite a newer one.
    private readonly SemaphoreSlim io = new(1, 1);
    private readonly Dictionary<string, int> server = new(StringComparer.Ordinal);
    private Dictionary<string, int> pending = new(StringComparer.Ordinal);
    private Batch? inFlight;
    private TaskCompletionSource? flushDone;
    private ClaimsPrincipal? principal;
    private ITimer? timer;
    private TimeSpan retryDelay = FlushDelay;
    private bool flushing;
    private bool unavailable;
    private bool disposed;
    private int revision;

    public BrowserSiteUsage(UserSiteUsageService service, ILogger<BrowserSiteUsage> logger, TimeProvider? time = null)
    {
        this.service = service;
        this.logger = logger;
        this.time = time ?? TimeProvider.System;
    }

    public event Action? Changed;

    public bool IsLoaded { get; private set; }
    public bool IsBusy { get; private set; }
    public string? Error { get; private set; }
    public string? SyncError { get; private set; }
    public string? ActionError { get; private set; }

    // @spec UX-037
    public int CountFor(SiteInfo site)
    {
        if (site.Source != SiteSource.Managed) return 0;
        var key = Key(site.Id);
        lock (gate)
        {
            long count = server.GetValueOrDefault(key) + (long)pending.GetValueOrDefault(key) +
                (inFlight?.Increments.GetValueOrDefault(key) ?? 0);
            return (int)Math.Min(int.MaxValue, count);
        }
    }

    // @spec UX-036
    public void RecordLaunch(SiteInfo site)
    {
        if (site.Source != SiteSource.Managed || !UserSiteUsageLimits.IsValidId(site.Id)) return;
        lock (gate)
        {
            if (principal is null || unavailable || disposed) return;
            var key = Key(site.Id);
            pending[key] = UserSiteUsageLimits.Add(pending.GetValueOrDefault(key), 1);
            if (inFlight is null && !flushing) ScheduleLocked(FlushDelay);
        }
        Notify();
    }

    // @spec UX-038
    public Task RefreshAsync()
    {
        ClaimsPrincipal? user;
        lock (gate) user = principal;
        return user is null ? Task.CompletedTask : RefreshAsync(user);
    }

    // @spec UX-038
    public async Task RefreshAsync(ClaimsPrincipal user)
    {
        int operation;
        lock (gate)
        {
            if (!BrowserProfileSnapshots.SameAccount(principal, user)) ResetLocked();
            if (BrowserProfileSnapshots.Account(user) is null)
            {
                Notify();
                return;
            }
            principal = user;
            operation = revision;
            unavailable = false;
        }
        try
        {
            await io.WaitAsync();
            try
            {
                if (!Current(operation)) return;
                var counts = await service.GetAsync(user);
                lock (gate)
                {
                    if (!Current(operation)) return;
                    server.Clear();
                    foreach (var (key, count) in counts) server[key] = count;
                    IsLoaded = true;
                    Error = null;
                }
            }
            finally
            {
                io.Release();
            }
        }
        // Unconfigured storage has no inner cause; connectivity and read failures are transient and keep queued launches.
        catch (Exception ex) when (ex is UserProfileUnavailableException { InnerException: null } or
            UserProfileRequestException { StatusCode: 401 or 403 })
        {
            lock (gate)
            {
                if (!Current(operation)) return;
                logger.LogWarning(ex, "Most Used storage is unavailable");
                unavailable = true;
                pending.Clear();
                timer?.Dispose();
                timer = null;
                IsLoaded = false;
                Error = "Most Used counts are unavailable for this account. Launches still work.";
            }
            Notify();
            return;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (!Current(operation)) return;
                logger.LogWarning(ex, "Most Used counts could not be loaded");
                Error = BrowserProfileSnapshots.IsProfileFailure(ex)
                    ? $"Most Used counts could not be loaded. Open Most Used again to retry. {ex.Message}"
                    : "Most Used counts could not be loaded. Open Most Used again to retry.";
            }
            Notify();
            return;
        }
        Notify();
    }

    // @spec UX-039
    public async Task ClearCountsAsync()
    {
        ClaimsPrincipal user;
        int operation;
        lock (gate)
        {
            if (principal is null || unavailable || IsBusy) return;
            user = principal;
            operation = revision;
            IsBusy = true;
            ActionError = null;
        }
        Notify();
        try
        {
            await io.WaitAsync();
            try
            {
                lock (gate)
                {
                    if (!Current(operation)) return;
                    // No batch is being sent while io is held; unsent launches are part of what is cleared.
                    pending.Clear();
                    inFlight = null;
                    timer?.Dispose();
                    timer = null;
                }
                await service.ClearAsync(user);
                lock (gate)
                {
                    if (!Current(operation)) return;
                    server.Clear();
                    SyncError = null;
                    retryDelay = FlushDelay;
                }
            }
            finally
            {
                io.Release();
            }
        }
        catch (Exception ex) when (BrowserProfileSnapshots.IsProfileFailure(ex))
        {
            lock (gate)
            {
                if (!Current(operation)) return;
                logger.LogWarning(ex, "Most Used counts could not be cleared");
                ActionError = $"Most Used counts could not be cleared. {ex.Message}";
            }
        }
        finally
        {
            Finish(operation);
        }
    }

    // @spec UX-038
    public void Clear()
    {
        lock (gate) ResetLocked();
        Notify();
    }

    // @spec UX-037
    public async ValueTask DisposeAsync()
    {
        int operation;
        Task active;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
            timer = null;
            operation = revision;
            active = flushDone?.Task ?? Task.CompletedTask;
        }
        try
        {
            await FinalFlushAsync().WaitAsync(DisposeFlushTimeout);
        }
        catch (TimeoutException)
        {
        }
        lock (gate) ResetLocked();

        async Task FinalFlushAsync()
        {
            // Let an active save finish, then make one best-effort attempt each for a retried batch and newer launches.
            await active;
            await FlushAsync(operation);
            await FlushAsync(operation);
        }
    }

    // @spec UX-037
    private async Task FlushAsync(int operation)
    {
        TaskCompletionSource done;
        lock (gate)
        {
            if (!Current(operation)) return;
            timer?.Dispose();
            timer = null;
            if (flushing || principal is null || (inFlight is null && pending.Count == 0)) return;
            flushing = true;
            flushDone = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            await FlushLockedAsync(operation);
        }
        finally
        {
            done.TrySetResult();
        }
        Notify();
    }

    private async Task FlushLockedAsync(int operation)
    {
        await io.WaitAsync();
        try
        {
            ClaimsPrincipal user;
            Batch batch;
            lock (gate)
            {
                if (!Current(operation)) return;
                if (inFlight is null)
                {
                    if (pending.Count == 0)
                    {
                        flushing = false;
                        return;
                    }
                    inFlight = TakeBatchLocked();
                }
                (user, batch) = (principal!, inFlight);
            }
            try
            {
                var counts = await service.RecordAsync(user, batch.Id, batch.Increments);
                lock (gate)
                {
                    if (!Current(operation)) return;
                    server.Clear();
                    foreach (var (key, count) in counts) server[key] = count;
                    inFlight = null;
                    flushing = false;
                    SyncError = null;
                    retryDelay = FlushDelay;
                    if (pending.Count > 0) ScheduleLocked(FlushDelay);
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    if (!Current(operation)) return;
                    flushing = false;
                    logger.LogWarning(ex, "Most Used counts could not be saved");
                    if (ex is UserProfileRequestException { StatusCode: 400 or 409 })
                    {
                        inFlight = null;
                        SyncError = "Some launches could not be counted.";
                        if (pending.Count > 0) ScheduleLocked(FlushDelay);
                    }
                    else
                    {
                        SyncError = "Most Used counts are not saved yet. Retrying.";
                        ScheduleLocked(retryDelay);
                        retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
                    }
                }
            }
        }
        finally
        {
            io.Release();
        }
    }

    private Batch TakeBatchLocked()
    {
        var increments = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in pending.Keys.Order(StringComparer.Ordinal).Take(UserSiteUsageService.MaxBatchKeys).ToArray())
        {
            var value = pending[key];
            var taken = Math.Min(value, UserSiteUsageService.MaxIncrement);
            increments[key] = taken;
            if (value == taken) pending.Remove(key);
            else pending[key] = value - taken;
        }
        return new(Guid.CreateVersion7(time.GetUtcNow()), increments);
    }

    private void ScheduleLocked(TimeSpan delay)
    {
        if (timer is not null || disposed) return;
        var operation = revision;
        timer = time.CreateTimer(_ => _ = FlushAsync(operation), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void ResetLocked()
    {
        revision++;
        timer?.Dispose();
        timer = null;
        principal = null;
        server.Clear();
        pending = new(StringComparer.Ordinal);
        inFlight = null;
        flushing = false;
        unavailable = false;
        retryDelay = FlushDelay;
        IsLoaded = false;
        IsBusy = false;
        Error = null;
        SyncError = null;
        ActionError = null;
    }

    private void Finish(int operation)
    {
        lock (gate)
        {
            if (!Current(operation)) return;
            IsBusy = false;
        }
        Notify();
    }

    private static string Key(string id) => UserSiteUsageLimits.ManagedPrefix + id;

    private bool Current(int operation) => operation == Volatile.Read(ref revision);

    private void Notify() => Changed?.Invoke();

    private sealed record Batch(Guid Id, Dictionary<string, int> Increments);
}
