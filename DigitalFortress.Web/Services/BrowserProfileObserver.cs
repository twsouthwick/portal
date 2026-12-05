using System.Security.Claims;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Revalidates one circuit's profile from account-scoped invalidations.
/// </summary>
// @spec UX-031 UX-032 UX-035 AUTH-040
public sealed class BrowserProfileObserver(
    UserProfileService profiles,
    BrowserProfileSnapshots snapshots,
    ILogger<BrowserProfileObserver> logger) : IDisposable
{
    private Lifetime? lifetime;

    public void Start(ClaimsPrincipal user, Func<Func<Task>, Task> dispatch, Func<bool> isCurrent)
    {
        Stop();
        snapshots.SetScope(user, profiles.InstanceId);
        if (BrowserProfileSnapshots.Account(user) is null) return;

        UserProfileChangeSubscription subscription;
        try
        {
            subscription = profiles.Subscribe(user);
        }
        catch (Exception exception) when (BrowserProfileSnapshots.IsProfileFailure(exception))
        {
            logger.LogWarning(exception, "Account profile change monitoring could not start.");
            snapshots.SetMonitoringUnavailable(true);
            return;
        }

        var active = new Lifetime(subscription);
        lifetime = active;
        _ = ObserveAsync(active, user, dispatch, isCurrent);
    }

    public void Stop()
    {
        var previous = lifetime;
        lifetime = null;
        if (previous is not null)
        {
            previous.Cancellation.Cancel();
            previous.Subscription.Dispose();
        }
        snapshots.SetMonitoringUnavailable(false);
    }

    public void Dispose() => Stop();

    private async Task ObserveAsync(
        Lifetime active, ClaimsPrincipal user, Func<Func<Task>, Task> dispatch, Func<bool> isCurrent)
    {
        bool Current() => ReferenceEquals(lifetime, active) &&
            !active.Token.IsCancellationRequested && isCurrent();

        try
        {
            while (Current())
            {
                var change = await active.Subscription.ReadAsync(active.Token);
                await dispatch(() =>
                {
                    if (!Current()) return Task.CompletedTask;
                    if (change == UserProfileChange.Unavailable)
                    {
                        snapshots.SetMonitoringUnavailable(true);
                        return Task.CompletedTask;
                    }

                    snapshots.SetMonitoringUnavailable(false);
                    active.Pending = true;
                    if (!active.Refreshing)
                    {
                        active.Refreshing = true;
                        _ = RefreshAsync(active, user, Current);
                    }
                    return Task.CompletedTask;
                });
            }
        }
        catch (OperationCanceledException) when (!Current())
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Account profile change monitoring stopped unexpectedly.");
            if (Current())
                await dispatch(() =>
                {
                    if (Current()) snapshots.SetMonitoringUnavailable(true);
                    return Task.CompletedTask;
                });
        }
        finally
        {
            if (ReferenceEquals(lifetime, active)) lifetime = null;
            active.Subscription.Dispose();
            active.Cancellation.Dispose();
        }
    }

    private async Task RefreshAsync(Lifetime active, ClaimsPrincipal user, Func<bool> isCurrent)
    {
        try
        {
            while (isCurrent() && active.Pending)
            {
                active.Pending = false;
                try
                {
                    await snapshots.ReadAsync(profiles, this, user, isCurrent, active.Token);
                }
                catch (Exception exception) when (BrowserProfileSnapshots.IsProfileFailure(exception))
                {
                    if (!isCurrent()) return;
                    logger.LogWarning(exception, "Live account profile refresh failed.");
                    snapshots.ReportFailure(this, user, profiles.InstanceId, exception);
                }
            }
        }
        catch (OperationCanceledException) when (!isCurrent())
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Live account profile refresh stopped unexpectedly.");
            if (isCurrent()) snapshots.ReportFailure(this, user, profiles.InstanceId, exception);
        }
        finally
        {
            active.Refreshing = false;
        }
    }

    private sealed class Lifetime
    {
        public Lifetime(UserProfileChangeSubscription subscription)
        {
            Subscription = subscription;
            Token = Cancellation.Token;
        }

        public UserProfileChangeSubscription Subscription { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token { get; }
        public bool Pending { get; set; }
        public bool Refreshing { get; set; }
    }
}
