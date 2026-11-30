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
}