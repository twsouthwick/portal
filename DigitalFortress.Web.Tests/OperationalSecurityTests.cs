using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.TestHost;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class OperationalSecurityTests
{
    // @spec RUNTIME-004
    [Fact]
    public async Task ProductionHealthEndpoints_AreAnonymousAndReturnOnlyStatus()
    {
        using var factory = CreateProductionFactory();
        using var client = factory.CreateClient();

        foreach (var endpoint in new[] { "/health", "/alive" })
        {
            using var response = await client.GetAsync(endpoint);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
        }
    }

    // @spec RUNTIME-010
    [Fact]
    public async Task SecurityHeaders_AreAppliedToAuthenticatedPagesAndStaticAssets()
    {
        using var factory = CreateProductionFactory(authenticateRequests: true, includeMappedContent: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var page = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        AssertBaselineHeaders(page);

        using var asset = await client.GetAsync("/dist/app.js");
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        AssertBaselineHeaders(asset);

        using var content = await client.GetAsync("/home/content/file.txt");
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        AssertBaselineHeaders(content);
    }

    // @spec RUNTIME-010
    [Fact]
    public async Task SecurityHeaders_CanBeConfigured()
    {
        using var factory = new DigitalFortressWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("SecurityHeaders:XFrameOptions", "SAMEORIGIN");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal("SAMEORIGIN", response.Headers.GetValues("X-Frame-Options").Single());
    }

    private static WebApplicationFactory<Program> CreateProductionFactory(
        bool authenticateRequests = false,
        bool includeMappedContent = false)
    {
        var factory = new DigitalFortressWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            if (includeMappedContent)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IDigitalFortressProvider>();
                    services.AddSingleton<IDigitalFortressProvider>(new TestContentProvider());
                });
            }

            if (authenticateRequests)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
                        options.DefaultScheme = TestAuthenticationHandler.SchemeName;
                    }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                        TestAuthenticationHandler.SchemeName, _ => { });
                });
            }
        });
        return factory;
    }

    private sealed class TestContentProvider : IDigitalFortressProvider
    {
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DigitalFortressDetails("Digital Fortress")
            {
                Sites = [new SiteInfo
                {
                    Id = "home",
                    Name = "Home",
                    Content = new TestFileProvider()
                }]
            });
    }

    private sealed class TestFileProvider : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath) =>
            string.Equals(subpath, "file.txt", StringComparison.Ordinal)
                ? new TestFileInfo()
                : new NotFoundFileInfo(subpath);

        public Microsoft.Extensions.Primitives.IChangeToken Watch(string filter) =>
            new Microsoft.Extensions.Primitives.CancellationChangeToken(CancellationToken.None);
    }

    private sealed class TestFileInfo : IFileInfo
    {
        public bool Exists => true;
        public long Length => 7;
        public string? PhysicalPath => null;
        public string Name => "file.txt";
        public DateTimeOffset LastModified => DateTimeOffset.MinValue;
        public bool IsDirectory => false;
        public Stream CreateReadStream() => new MemoryStream(Encoding.UTF8.GetBytes("content"));
    }

    private static void AssertBaselineHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(
            "strict-origin-when-cross-origin",
            response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "OperationalSecurityTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "test-user")],
                Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
