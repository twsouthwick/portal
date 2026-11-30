namespace DigitalFortress.Web.Browser;

/// <summary>
/// Service for client-side browser operations including URL launching and browser detection
/// </summary>
public interface IClientBrowserSession
{
    /// <summary>
    /// Opens a URL in a new browser tab
    /// </summary>
    /// <param name="url">The URL to open</param>
    Task OpenUrlInNewTabAsync(string url);

    /// <summary>
    /// Attempts to launch an app protocol URL and detects if it succeeded
    /// </summary>
    /// <param name="url">The app protocol URL to launch</param>
    /// <returns>True if the app likely launched, false otherwise</returns>
    Task<bool> LaunchAppUrlAsync(string url);

    /// <summary>
    /// Gets information about the client's browser and platform
    /// </summary>
    /// <returns>Browser information including browser name, version, platform, device type, and private mode status</returns>
    Task<BrowserInfo> GetBrowserInfoAsync();
}
