using Microsoft.Extensions.FileProviders;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalFortress.Web.Services;

internal sealed partial class FileDigitalFortressProvider(IFileProvider files) : IDigitalFortressProvider
{
    private readonly Task<Services.DigitalFortressDetails> _task = CreateSite(files);

    public async ValueTask<Services.DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) => await _task;

    // @spec SITE-027 SITE-028
    public static async Task<Services.DigitalFortressDetails> CreateSite(IFileProvider files)
    {
        var details = await DigitalFortressDetails.Parse(files.GetFileInfo("manifest.json"));
        var subsites = await ParseAllSiteDetails(files).ToListAsync();

        return new(details.Name)
        {
            Description = details.Description,
            HomeNetworkCidrs = details.GetHomeNetworkCidrs(),
            Sites = subsites,
        };
    }

    private static async IAsyncEnumerable<SiteInfo> ParseAllSiteDetails(IFileProvider files)
    {
        foreach (var entry in files.GetDirectoryContents(string.Empty))
        {
            if (entry is { Exists: true, IsDirectory: true, Name: { } name })
            {
                if (await ParseSiteDetails(files.GetSubdirectory(name)) is { } details)
                {
                    yield return details;
                }
            }
        }
    }

    private static async ValueTask<SiteInfo?> ParseSiteDetails(IFileProvider dir)
    {
        if (dir.GetFileInfo("manifest.json") is { Exists: true, IsDirectory: false } manifest)
        {
            using var stream = manifest.CreateReadStream();

            if (await JsonSerializer.DeserializeAsync(stream, DigitalFortressJsonContext.Default.SiteInfo) is { } details)
            {
                var content = dir.GetSubdirectory("content");
                var usageInstructions = await GetStringOrNull(dir.GetFileInfo("usage.md"));

                return details with
                {
                    Content = content,
                    UsageInstructions = usageInstructions
                };
            }
        }

        return null;
    }

    private static async ValueTask<string> GetStringOrNull(IFileInfo? file)
    {
        if (file is { Exists: true, IsDirectory: false })
        {
            using var stream = file.CreateReadStream();
            using var reader = new StreamReader(stream);

            return await reader.ReadToEndAsync();
        }

        return string.Empty;
    }

    private sealed class DigitalFortressDetails
    {
        public string Name
        {
            get => field ?? "Digital Fortress";
            set;
        }

        public string Description
        {
            get => field ?? string.Empty;
            set;
        }

        public JsonElement HomeNetworkCidrs { get; set; }

        public IReadOnlyList<string>? GetHomeNetworkCidrs()
        {
            if (HomeNetworkCidrs.ValueKind == JsonValueKind.Undefined)
            {
                return null;
            }

            if (HomeNetworkCidrs.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("homeNetworkCidrs must be an array of IPv4 or IPv6 CIDR strings.");
            }

            var ranges = new List<string>();
            foreach (var entry in HomeNetworkCidrs.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("homeNetworkCidrs must contain only IPv4 or IPv6 CIDR strings.");
                }

                ranges.Add(entry.GetString()!);
            }

            return ranges;
        }

        public static async ValueTask<DigitalFortressDetails> Parse(IFileInfo? file)
        {
            if (file is { Exists: true })
            {
                using var stream = file.CreateReadStream();

                if (await JsonSerializer.DeserializeAsync(stream, DigitalFortressJsonContext.Default.DigitalFortressDetails) is { } result)
                {
                    return result;
                }
            }

            return new();
        }
    }

    [JsonSerializable(typeof(SiteInfo))]
    [JsonSerializable(typeof(DigitalFortressDetails))]
    [JsonSourceGenerationOptions(
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        RespectNullableAnnotations = true,
        Converters = [typeof(JsonStringEnumConverter<AppStore>)]
        )]
    private sealed partial class DigitalFortressJsonContext : JsonSerializerContext
    {
    }
}
