using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.FluentUI.AspNetCore.Components;
using DigitalFortress.Web.Browser;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Source-generated JSON metadata for the web project's own HTTP and JavaScript interop payloads.
/// </summary>
/// @spec DELIVERY-036
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(ClientManifest))]
[JsonSerializable(typeof(NativeOidcMetadata))]
[JsonSerializable(typeof(BrowserInfo))]
[JsonSerializable(typeof(LocalStorageSiteClickTracker.SiteClickData))]
[JsonSerializable(typeof(PreferenceMigration))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(KeyCode[]))]
[JsonSerializable(typeof(UserProfileDocument))]
[JsonSerializable(typeof(UserProfileSiteInput))]
[JsonSerializable(typeof(UserProfileCreatedSite))]
[JsonSerializable(typeof(UserProfileMigrationInput))]
[JsonSerializable(typeof(UserProfileMigrationResponse))]
internal sealed partial class WebJsonContext : JsonSerializerContext
{
}
