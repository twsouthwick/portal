using Microsoft.Extensions.Hosting;

namespace DigitalFortress.Core;

public sealed class DigitalFortressProviderBuilder(IHostApplicationBuilder host)
{
    public IHostApplicationBuilder Host { get; } = host;

    internal List<Func<IServiceProvider, IDigitalFortressProvider?>> ProviderFactories { get; } = [];

    internal Func<IServiceProvider, IDigitalFortressProvider>? FallbackProviderFactory { get; private set; }

    public DigitalFortressProviderBuilder AddProvider(Func<IServiceProvider, IDigitalFortressProvider?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ProviderFactories.Add(factory);
        return this;
    }

    public DigitalFortressProviderBuilder AddFallbackProvider(Func<IServiceProvider, IDigitalFortressProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (FallbackProviderFactory is not null)
        {
            throw new InvalidOperationException("A fallback Digital Fortress provider is already registered.");
        }

        FallbackProviderFactory = factory;
        return this;
    }
}
