using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using DigitalFortress.Web.Services;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace DigitalFortress.Web.Tests;

[CollectionDefinition("Kubernetes environment", DisableParallelization = true)]
public sealed class KubernetesEnvironmentCollection;

[Collection("Kubernetes environment")]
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

    // @spec SITE-005 SITE-026 SITE-030
    [Fact]
    public async Task Registration_CombinesConfiguredFilesAndKubeconfig()
    {
        var oldConfig = Environment.GetEnvironmentVariable("KUBECONFIG");
        var oldHost = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST");
        var directory = Path.Combine(Path.GetTempPath(), $"digital-fortress-provider-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var serverBuilder = WebApplication.CreateSlimBuilder();
            serverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var server = serverBuilder.Build();
            server.MapGet("/apis/digitalfortress.swick.app/v1alpha1/digitalfortresssites", async (HttpContext context) =>
            {
                if (context.Request.Query["watch"] == "true")
                {
                    await context.Response.StartAsync(context.RequestAborted);
                    await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
                    return Results.Empty;
                }

                return Results.Json(new
                {
                    metadata = new { resourceVersion = "1" },
                    items = new[]
                    {
                        new { metadata = new { name = "shared", @namespace = "first" }, spec = new { id = "shared", name = "Kubernetes shared" } },
                        new { metadata = new { name = "cluster", @namespace = "second" }, spec = new { id = "cluster", name = "Cluster" } }
                    }
                });
            });
            await server.StartAsync();
            var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            var sites = Path.Combine(directory, "sites");
            Directory.CreateDirectory(Path.Combine(sites, "shared"));
            await File.WriteAllTextAsync(Path.Combine(sites, "manifest.json"), """{"name":"File Digital Fortress"}""");
            await File.WriteAllTextAsync(Path.Combine(sites, "shared", "manifest.json"), """{"id":"shared","name":"File shared"}""");
            var kubeconfig = Path.Combine(directory, "kubeconfig");
            await File.WriteAllTextAsync(kubeconfig, $"""
                apiVersion: v1
                kind: Config
                clusters:
                - name: test
                  cluster:
                    server: {address}
                contexts:
                - name: test
                  context:
                    cluster: test
                    user: test
                current-context: test
                users:
                - name: test
                  user:
                    token: test
                """);
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", null);
            Environment.SetEnvironmentVariable("KUBECONFIG", kubeconfig);
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration["SITE_PATH"] = sites;
            builder.Configuration["DIGITAL_FORTRESS_KUBERNETES_NAMESPACE"] = "test";
            builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile().AddKubernetes());
            using var host = builder.Build();
            await host.StartAsync();

            var details = await WaitForCatalogAsync(host.Services.GetRequiredService<IDigitalFortressProvider>());
            Assert.Equal("File Digital Fortress", details.Name);
            Assert.Collection(details.Sites,
                site => Assert.Equal("File shared", site.Name),
                site => Assert.Equal("Cluster", site.Name));

            var customBuilder = Host.CreateApplicationBuilder();
            customBuilder.Configuration["SITE_PATH"] = sites;
            var statusProvider = new UnavailableSiteStatusProvider();
            customBuilder.Services.AddSingleton<ISiteStatusProvider<KubernetesDigitalFortressSiteResource>>(statusProvider);
            customBuilder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile().AddKubernetes());
            using var customHost = customBuilder.Build();
            await customHost.StartAsync();
            var customDetails = await WaitForCatalogAsync(customHost.Services.GetRequiredService<IDigitalFortressProvider>());
            Assert.Collection(customDetails.Sites,
                site => { Assert.Equal("File shared", site.Name); Assert.True(site.IsAvailable); },
                site => { Assert.Equal("Cluster", site.Name); Assert.False(site.IsAvailable); });
            Assert.Equal(2, statusProvider.Calls);
            await customHost.StopAsync();
            await host.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", oldConfig);
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", oldHost);
            Directory.Delete(directory, recursive: true);
        }
    }

    // @spec SITE-030 SITE-033 SITE-035
    [Fact]
    public async Task InvalidKubeconfig_DoesNotPreventHostStartupAndPublishesUnavailable()
    {
        var oldConfig = Environment.GetEnvironmentVariable("KUBECONFIG");
        var oldHost = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST");
        var directory = Path.Combine(Path.GetTempPath(), $"digital-fortress-provider-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var kubeconfig = Path.Combine(directory, "invalid-kubeconfig");
            await File.WriteAllTextAsync(kubeconfig, "apiVersion: [");
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", null);
            Environment.SetEnvironmentVariable("KUBECONFIG", kubeconfig);
            var builder = Host.CreateApplicationBuilder();
            builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddKubernetes());
            using var host = builder.Build();

            await host.StartAsync();

            var provider = host.Services.GetRequiredService<IDigitalFortressProvider>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                try
                {
                    await provider.GetSiteDetailsAsync(timeout.Token);
                }
                catch (DigitalFortressCatalogUnavailableException)
                {
                    break;
                }
                await Task.Delay(20, timeout.Token);
            }

            await host.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", oldConfig);
            Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", oldHost);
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

    private static async Task<DigitalFortressDetails> WaitForCatalogAsync(IDigitalFortressProvider provider)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return await provider.GetSiteDetailsAsync();
            }
            catch (DigitalFortressCatalogUnavailableException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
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

    private sealed class UnavailableSiteStatusProvider : ISiteStatusProvider<KubernetesDigitalFortressSiteResource>
    {
        public int Calls { get; private set; }
        public ValueTask<SiteStatus> GetSiteStatusAsync(
            KubernetesDigitalFortressSiteResource site, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(SiteStatus.Unavailable);
        }
    }
}
