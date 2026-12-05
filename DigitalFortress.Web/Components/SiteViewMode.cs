namespace DigitalFortress.Web.Components;

/// <summary>
/// Defines how sites are displayed and organized
/// </summary>
public enum SiteViewMode
{
    /// <summary>
    /// Show categories only when the visible catalog is larger than <see cref="SiteBrowsingView.FlatSiteLimit"/>
    /// </summary>
    Automatic,

    /// <summary>
    /// Group sites by their categories
    /// </summary>
    Categories,

    /// <summary>
    /// Show every site once in a single alphabetical list
    /// </summary>
    AllSites,

    /// <summary>
    /// Sort sites by frequency of use (most clicked first)
    /// </summary>
    Frequency
}

// Razor component metadata roots nested types, which triggers an AOT warning for nested enums.
internal enum SiteBrowsingLayout
{
    Categories,
    AllSites,
    Frequency
}