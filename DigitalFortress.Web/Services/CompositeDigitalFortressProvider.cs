using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace DigitalFortress.Web.Services;

public sealed class CompositeDigitalFortressProvider : IDigitalFortressProvider
{
    private readonly IReadOnlyList<IDigitalFortressProvider> _providers;

    public CompositeDigitalFortressProvider(params IDigitalFortressProvider[] providers)
    {
        _providers = providers;
    }

    public async ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default)
    {
        DigitalFortressDetails? digitalFortress = null;
        var sites = new List<SiteInfo>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in _providers)
        {
            var details = await provider.GetSiteDetailsAsync(cancellationToken);
            digitalFortress ??= details;
            foreach (var site in details.Sites)
            {
                if (ids.Add(site.Id))
                {
                    sites.Add(site);
                }
            }
        }

        return (digitalFortress ?? new DigitalFortressDetails("Digital Fortress")) with { Sites = sites };
    }

    public async ValueTask<SiteInfo?> GetSiteAsync(string siteId, CancellationToken cancellationToken = default)
    {
        foreach (var provider in _providers)
        {
            if (await provider.GetSiteAsync(siteId, cancellationToken) is { } site)
            {
                return site;
            }
        }

        return null;
    }

    // @spec SITE-034
    public IChangeToken GetChangeToken()
    {
        var tokens = _providers
            .Select(provider => provider.GetChangeToken())
            .Where(token => !ReferenceEquals(token, NullChangeToken.Singleton))
            .ToArray();
        return tokens.Length switch
        {
            0 => NullChangeToken.Singleton,
            1 => tokens[0],
            _ => new CompositeChangeToken(tokens)
        };
    }
}
