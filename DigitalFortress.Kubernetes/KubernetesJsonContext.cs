using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalFortress.Kubernetes;

/// <summary>
/// Source-generated JSON metadata for DigitalFortressSite custom resources.
/// </summary>
/// @spec DELIVERY-036
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(KubernetesDigitalFortressSiteResource))]
internal sealed partial class KubernetesJsonContext : JsonSerializerContext
{
}