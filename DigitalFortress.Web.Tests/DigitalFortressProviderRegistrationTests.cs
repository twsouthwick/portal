using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using DigitalFortress.Web.Services;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class DigitalFortressProviderRegistrationTests
{
    [Fact]
    public async Task FileFallback_IsUsedOnlyWhenNoOtherProviderIsAvailable()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"digital-fortress-provider-test-{Guid.NewGuid():N}");
        var sites = Path.Combine(directory, "sites");
        Directory.CreateDirectory(sites);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(sites, "manifest.json"), """{"name":"Bundled"}""");

            var builder = Host.CreateApplicationBuilder();
            builder.Environment.ContentRootFileProvider = new PhysicalFileProvider(directory);
            builder.Configuration["SITE_PATH"] = null;
            builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile().AddProvider(_ => null));
            using (var host = builder.Build())
            {
                var details = await host.Services.GetRequiredService<IDigitalFortressProvider>().GetSiteDetailsAsync();
                Assert.Equal("Bundled", details.Name);
            }

            var otherBuilder = Host.CreateApplicationBuilder();
            otherBuilder.Environment.ContentRootFileProvider = new PhysicalFileProvider(directory);
            otherBuilder.Configuration["SITE_PATH"] = null;
            otherBuilder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile().AddProvider(_ => new TestProvider()));
            using var otherHost = otherBuilder.Build();
            var otherDetails = await otherHost.Services.GetRequiredService<IDigitalFortressProvider>().GetSiteDetailsAsync();
            Assert.Equal("Other", otherDetails.Name);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // @spec SITE-027
    [Theory]
    [InlineData("""["172.20.12.34/20","fd42::1/48"]""")]
    [InlineData("""["0.0.0.0/0","192.0.2.1/32","::/0","2001:db8::1/128","::ffff:192.0.2.1/120"]""")]
    [InlineData("[]")]
    public async Task FileManifest_ProjectsConfiguredHomeNetworks(string ranges)
    {
        var details = await LoadFileManifest($$"""{"name":"File Digital Fortress","homeNetworkCidrs":{{ranges}}}""");
        var json = JsonSerializer.Serialize(ClientManifest.Create(details, new ClaimsPrincipal()), JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(json);

        Assert.Equal(
            JsonSerializer.Deserialize<string[]>(ranges),
            document.RootElement.GetProperty("homeNetworkCidrs").EnumerateArray().Select(entry => entry.GetString()).ToArray());
    }

    // @spec SITE-027
    [Fact]
    public async Task FileManifest_OmitsUnconfiguredHomeNetworks()
    {
        var details = await LoadFileManifest("""{"name":"File Digital Fortress"}""");
        var json = JsonSerializer.Serialize(ClientManifest.Create(details, new ClaimsPrincipal()), JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("homeNetworkCidrs", out _));
    }

    // @spec SITE-028
    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("""["10.0.0.0/8",null]""")]
    [InlineData("""["10.0.0.0/8","not-a-cidr"]""")]
    [InlineData("""["10.0.0.0/33"]""")]
    [InlineData("""["fd00::/129"]""")]
    [InlineData("""["10.0.0.1"]""")]
    [InlineData("""["192.168.001.001/24"]""")]
    [InlineData("""["::ffff:192.168.01.1/120"]""")]
    [InlineData("""["fe80::1%2/64"]""")]
    [InlineData("""["1:2:3:4:5:6:7::8/64"]""")]
    [InlineData("""["10.0.0.1/000"]""")]
    [InlineData("""["::1/0000"]""")]
    [InlineData("""[" 10.0.0.0/8"]""")]
    public async Task FileManifest_RejectsInvalidHomeNetworks(string ranges)
    {
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => LoadFileManifest($$"""{"name":"File Digital Fortress","homeNetworkCidrs":{{ranges}}}"""));

        Assert.Contains("homeNetworkCidrs", exception.Message);
    }

    private static async Task<DigitalFortressDetails> LoadFileManifest(string json)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"digital-fortress-provider-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "manifest.json"), json);
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration["SITE_PATH"] = directory;
            builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile());
            using var host = builder.Build();
            return await host.Services.GetRequiredService<IDigitalFortressProvider>().GetSiteDetailsAsync();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class TestProvider : IDigitalFortressProvider
    {
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DigitalFortressDetails("Other"));
    }

}
