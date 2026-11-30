using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace DigitalFortress.Web.Services;

public interface IDigitalFortressProvider
{
    ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default);

    async ValueTask<SiteInfo?> GetSiteAsync(string siteId, CancellationToken cancellationToken = default)
    {
        var details = await GetSiteDetailsAsync(cancellationToken);
        return details.Sites.FirstOrDefault(site =>
            string.Equals(site.Id, siteId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns a token that is signaled when this provider publishes a new catalog or availability state.
    /// Callers should obtain the token before reading the catalog so concurrent publications are not lost.
    /// </summary>
    /// @spec SITE-034
    IChangeToken GetChangeToken() => NullChangeToken.Singleton;
}
