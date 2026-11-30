namespace DigitalFortress.Web.Services;

/// <summary>
/// Indicates that a live catalog source has not synchronized or is currently unavailable.
/// </summary>
/// @spec SITE-035
public sealed class DigitalFortressCatalogUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
