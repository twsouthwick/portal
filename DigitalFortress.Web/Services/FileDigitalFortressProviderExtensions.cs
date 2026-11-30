using Microsoft.Extensions.FileProviders;

namespace DigitalFortress.Web.Services;

public static class FileDigitalFortressProviderExtensions
{
    public static DigitalFortressProviderBuilder AddFile(this DigitalFortressProviderBuilder digitalFortress)
    {
        digitalFortress.AddProvider(_ => digitalFortress.Host.Configuration["SITE_PATH"] is { } path
            ? new FileDigitalFortressProvider(GetFileProvider(path))
            : null);
        return digitalFortress.AddFallbackProvider(_ =>
            new FileDigitalFortressProvider(digitalFortress.Host.Environment.ContentRootFileProvider.GetSubdirectory("sites")));
    }

    private static IFileProvider GetFileProvider(string path)
    {
        if (File.Exists(path) && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return new ZipFileProvider(path);
        }

        if (Directory.Exists(path))
        {
            return new PhysicalFileProvider(path);
        }

        throw new FileNotFoundException($"SITE_PATH '{path}' does not exist or is not a valid ZIP file or directory.");
    }
}
