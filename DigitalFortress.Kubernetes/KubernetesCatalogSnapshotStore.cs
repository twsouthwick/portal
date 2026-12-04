using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Logging;
using DigitalFortress.Core;

namespace DigitalFortress.Kubernetes;

public enum KubernetesCatalogStatus
{
    Synchronizing,
    Available,
    Unavailable
}

/// <summary>
/// An immutable published Kubernetes catalog state.
/// </summary>
public sealed record KubernetesCatalogState(
    KubernetesCatalogStatus Status, DigitalFortressDetails? Details = null, Exception? Error = null)
{
    public static KubernetesCatalogState Synchronizing { get; } = new(KubernetesCatalogStatus.Synchronizing);
}

/// <summary>
/// Owns the published Kubernetes catalog snapshot and its renewable change token.
/// </summary>
public sealed class KubernetesCatalogSnapshotStore
{
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private KubernetesCatalogState _state = KubernetesCatalogState.Synchronizing;
    private CancellationTokenSource _source = new();
    private IChangeToken _token;

    public KubernetesCatalogSnapshotStore(ILogger<KubernetesCatalogSnapshotStore>? logger = null)
    {
        _logger = logger ?? NullLogger<KubernetesCatalogSnapshotStore>.Instance;
        _token = new CancellationChangeToken(_source.Token);
    }

    public KubernetesCatalogState Current
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    // @spec SITE-034
    public IChangeToken GetChangeToken()
    {
        lock (_lock)
        {
            return _token;
        }
    }

    // @spec SITE-034
    public void Publish(KubernetesCatalogState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CancellationTokenSource previous;
        lock (_lock)
        {
            _state = state;
            previous = _source;
            _source = new CancellationTokenSource();
            _token = new CancellationChangeToken(_source.Token);
        }

        try
        {
            previous.Cancel();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A Kubernetes catalog change subscriber failed.");
        }
    }
}
