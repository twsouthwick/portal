using Microsoft.AspNetCore.StaticFiles;
using System.Security.Claims;

namespace DigitalFortress.Web.Services;

public static class SiteDetailsExtensions
{
    public static void AddDigitalFortressProvider(this IHostApplicationBuilder host, Action<DigitalFortressProviderBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var digitalFortress = new DigitalFortressProviderBuilder(host);
        configure(digitalFortress);

        host.Services.AddSingleton<IDigitalFortressProvider>(services =>
        {
            var providers = new List<IDigitalFortressProvider>();
            foreach (var factory in digitalFortress.ProviderFactories)
            {
                if (factory(services) is { } provider)
                {
                    providers.Add(provider);
                }
            }

            if (providers.Count == 0 && digitalFortress.FallbackProviderFactory is { } fallbackFactory)
            {
                providers.Add(fallbackFactory(services));
            }

            return new CompositeDigitalFortressProvider([.. providers]);
        });
    }

    public static bool IsAuthorized(this SiteInfo info, IReadOnlyCollection<string> roles)
    {
        if (info.Roles.Count == 0)
        {
            return true;
        }

        foreach (var role in info.Roles)
        {
            if (roles.Contains(role))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAuthorized(this SiteInfo info, ClaimsPrincipal user)
    {
        if (info.Roles.Count == 0)
        {
            return true;
        }

        foreach (var role in info.Roles)
        {
            if (user.IsInRole(role))
            {
                return true;
            }
        }

        return false;
    }

    public static void MapSiteContentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/{siteId}/content/{**path}", async (
            string siteId, string? path, HttpContext context, IDigitalFortressProvider digitalFortress, CancellationToken cancellationToken) =>
        {
            SiteInfo? site;
            try
            {
                site = await digitalFortress.GetSiteAsync(siteId, cancellationToken);
            }
            catch (DigitalFortressCatalogUnavailableException)
            {
                // @spec SITE-035
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Site content is temporarily unavailable.");
            }

            if (site is null)
            {
                return Results.NotFound();
            }

            if (!site.IsAuthorized(context.User))
            {
                return Results.Forbid();
            }

            if (string.IsNullOrEmpty(path) || path.Split('/', '\\').Any(segment => segment is "." or "..") ||
                site.Content?.GetFileInfo(path) is not { Exists: true, IsDirectory: false } fileInfo)
            {
                return Results.NotFound();
            }

            DateTimeOffset? lastModified = fileInfo.LastModified == DateTimeOffset.MinValue ? null : fileInfo.LastModified;
            return Results.File(
                fileInfo.CreateReadStream(),
                GetContentType(fileInfo.Name),
                fileInfo.Name,
                lastModified,
                enableRangeProcessing: true);
        })
        .RequireAuthorization()
        .DisableAntiforgery();
    }

    private static string GetContentType(string fileName)
    {
        var provider = new FileExtensionContentTypeProvider();
        return provider.TryGetContentType(fileName, out var contentType)
            ? contentType
            : "application/octet-stream";
    }
}
