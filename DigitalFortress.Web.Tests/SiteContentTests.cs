using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class SiteContentTests
{
    // @spec AUTH-004 AUTH-005 AUTH-016 SITE-023 SITE-029 SITE-035
    [Theory]
    [InlineData(null)]
    [InlineData("192.0.2.0/24")]
    [InlineData("0.0.0.0/0")]
    public async Task Content_UsesCurrentSiteRolesAndResources(string? homeNetworkCidr)
    {
        var provider = new MutableProvider
        {
            HomeNetworkCidrs = homeNetworkCidr is null ? null : [homeNetworkCidr]
        };
        using var factory = new DigitalFortressWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDigitalFortressProvider>();
                services.AddSingleton<IDigitalFortressProvider>(provider);
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "test";
                    options.DefaultChallengeScheme = "test";
                    options.DefaultForbidScheme = "test";
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/home/content/file.txt")).StatusCode);
        provider.Sites = [new SiteInfo { Id = "home", Name = "Home", Content = new TestFileProvider() }];
        var response = await client.GetAsync("/home/content/file.txt");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("content", await response.Content.ReadAsStringAsync());
        Assert.False(response.Content.Headers.Contains("Last-Modified"));

        provider.Sites = [new SiteInfo { Id = "home", Name = "Home", IsAvailable = false, Roles = ["media"], Content = new TestFileProvider() }];
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/home/content/file.txt")).StatusCode);
        provider.Sites = [new SiteInfo { Id = "home", Name = "Home", IsAvailable = false, Roles = ["admin"], Content = new TestFileProvider() }];
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/home/content/file.txt")).StatusCode);
        provider.Sites = [];
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/home/content/file.txt")).StatusCode);

        var lastModified = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        provider.Sites = [new SiteInfo { Id = "home", Name = "Home", Content = new TestFileProvider(lastModified) }];
        response = await client.GetAsync("/home/content/file.txt");
        Assert.Equal(lastModified, response.Content.Headers.LastModified);

        provider.Failure = new DigitalFortressCatalogUnavailableException("not synchronized");
        response = await client.GetAsync("/home/content/file.txt");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    // @spec AUTH-004
    [Theory]
    [InlineData("media", HttpStatusCode.OK)]
    [InlineData("admin", HttpStatusCode.Forbidden)]
    public async Task Content_AuthorizesByRolesAloneIgnoringPresentationFlagsAndRemoteAddress(string role, HttpStatusCode expected)
    {
        var provider = new MutableProvider
        {
            Sites = [new SiteInfo { Id = "home", Name = "Home", IsPrivate = true, IsInternal = true, Roles = [role], Content = new TestFileProvider() }]
        };
        using var factory = new DigitalFortressWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDigitalFortressProvider>();
                services.AddSingleton<IDigitalFortressProvider>(provider);
                services.AddSingleton<IStartupFilter, RemoteAddressStartupFilter>();
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "test";
                    options.DefaultChallengeScheme = "test";
                    options.DefaultForbidScheme = "test";
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        Assert.Equal(expected, (await client.GetAsync("/home/content/file.txt")).StatusCode);
    }

    private sealed class RemoteAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class MutableProvider : IDigitalFortressProvider
    {
        public IReadOnlyList<SiteInfo> Sites { get; set; } = [];
        public IReadOnlyList<string>? HomeNetworkCidrs { get; set; }
        public Exception? Failure { get; set; }
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            Failure is not null ? ValueTask.FromException<DigitalFortressDetails>(Failure) : ValueTask.FromResult(new DigitalFortressDetails("Digital Fortress") { Sites = Sites, HomeNetworkCidrs = HomeNetworkCidrs });
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "user"), new Claim(ClaimTypes.Role, "media")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class TestFileProvider(DateTimeOffset? lastModified = null) : IFileProvider
    {
        public IFileInfo GetFileInfo(string subpath) => subpath == "file.txt" ? new TestFileInfo(lastModified) : new NotFoundFileInfo(subpath);
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class TestFileInfo(DateTimeOffset? lastModified) : IFileInfo
    {
        public bool Exists => true;
        public long Length => 7;
        public string? PhysicalPath => null;
        public string Name => "file.txt";
        public DateTimeOffset LastModified => lastModified ?? DateTimeOffset.MinValue;
        public bool IsDirectory => false;
        public Stream CreateReadStream() => new MemoryStream(Encoding.UTF8.GetBytes("content"));
    }
}
