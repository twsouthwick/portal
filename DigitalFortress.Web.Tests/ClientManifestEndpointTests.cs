using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class ClientManifestEndpointTests
{
    private const string AuthenticationScheme = "ClientManifestBearer";
    private const string Audience = "digital-fortress-api";
    private const string Issuer = "https://identity.test";
    private static readonly SymmetricSecurityKey SigningKey =
        new(RandomNumberGenerator.GetBytes(32));

    // @spec AUTH-008 AUTH-009 SITE-017
    [Fact]
    public async Task Manifest_RequiresBearerTokenAndRejectsInvalidTokens()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var missingToken = await client.GetAsync("/api/manifest");

        Assert.Equal(HttpStatusCode.Unauthorized, missingToken.StatusCode);
        Assert.Equal("application/problem+json", missingToken.Content.Headers.ContentType?.MediaType);
        Assert.Contains(missingToken.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
        using var missingBody = JsonDocument.Parse(await missingToken.Content.ReadAsStringAsync());
        Assert.Equal(401, missingBody.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(0, provider.Calls);

        foreach (var token in new[]
        {
            CreateToken("admin", "different-api"),
            CreateToken("admin", issuer: "https://other-identity.test"),
            CreateToken("admin", expires: DateTime.UtcNow.AddMinutes(-10)),
            CreateToken("admin", signingKey: new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)))
        })
        {
            using var invalidRequest = AuthorizedRequest(token);
            var invalidToken = await client.SendAsync(invalidRequest);

            Assert.Equal(HttpStatusCode.Unauthorized, invalidToken.StatusCode);
            Assert.Equal("application/problem+json", invalidToken.Content.Headers.ContentType?.MediaType);
        }

        Assert.Equal(0, provider.Calls);
    }

    // @spec AUTH-010 AUTH-011 AUTH-014
    [Fact]
    public async Task Manifest_UsesBearerRolesAndReturnsOnlyTheClientContract()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        using var request = AuthorizedRequest(CreateToken("media"));

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();
        using var manifest = JsonDocument.Parse(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(body))}\""),
            response.Headers.ETag);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains("Authorization", response.Headers.Vary);
        Assert.Contains("Cookie", response.Headers.Vary);
        Assert.True(response.Headers.ETag?.IsWeak is false);
        var sites = manifest.RootElement.GetProperty("sites").EnumerateArray().ToArray();
        Assert.Equal(["public", "media"], sites.Select(site => site.GetProperty("id").GetString()!).ToArray());
        Assert.True(sites[1].GetProperty("isPrivate").GetBoolean());
        Assert.True(sites[1].GetProperty("isInternal").GetBoolean());
        Assert.DoesNotContain("roles", sites[1].ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("content", sites[1].ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, provider.Calls);
    }

    // @spec AUTH-012 AUTH-013 AUTH-014
    [Fact]
    public async Task Manifest_EtagsFilteredRepresentationsAndHonorsConditionalRequests()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();

        using var mediaRequest = AuthorizedRequest(CreateToken("media"));
        var mediaResponse = await client.SendAsync(mediaRequest);
        var mediaTag = Assert.IsType<EntityTagHeaderValue>(mediaResponse.Headers.ETag);

        using var adminRequest = AuthorizedRequest(CreateToken("admin"));
        var adminResponse = await client.SendAsync(adminRequest);
        var adminTag = Assert.IsType<EntityTagHeaderValue>(adminResponse.Headers.ETag);
        Assert.NotEqual(mediaTag, adminTag);

        using var conditionalRequest = AuthorizedRequest(CreateToken("media"));
        conditionalRequest.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(mediaTag.Tag, isWeak: true));
        conditionalRequest.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"other\""));
        var notModified = await client.SendAsync(conditionalRequest);

        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());
        Assert.Equal(mediaTag, notModified.Headers.ETag);
        Assert.True(notModified.Headers.CacheControl?.Private);
        Assert.True(notModified.Headers.CacheControl?.NoCache);

        using var wildcardRequest = AuthorizedRequest(CreateToken("media"));
        wildcardRequest.Headers.TryAddWithoutValidation("If-None-Match", "*");
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(wildcardRequest)).StatusCode);

        provider.Details = DigitalFortressDetails("Changed");
        using var changedRequest = AuthorizedRequest(CreateToken("media"));
        changedRequest.Headers.IfNoneMatch.Add(mediaTag);
        var changed = await client.SendAsync(changedRequest);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(mediaTag, changed.Headers.ETag);
        Assert.Equal(5, provider.Calls);
    }

    // @spec SITE-037
    [Fact]
    public async Task Manifest_AvailabilityChangesEtagWithoutHidingOfflineSites()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        using var firstRequest = AuthorizedRequest(CreateToken("media"));
        var first = await client.SendAsync(firstRequest);

        provider.Details = provider.Details with
        {
            Sites = [.. provider.Details.Sites.Select(site => site with { IsAvailable = false })]
        };
        using var changedRequest = AuthorizedRequest(CreateToken("media"));
        changedRequest.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        var changed = await client.SendAsync(changedRequest);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(first.Headers.ETag, changed.Headers.ETag);
        using var body = JsonDocument.Parse(await changed.Content.ReadAsStringAsync());
        var sites = body.RootElement.GetProperty("sites").EnumerateArray().ToArray();
        Assert.Equal(["public", "media"], sites.Select(site => site.GetProperty("id").GetString()));
        Assert.All(sites, site => Assert.False(site.GetProperty("isAvailable").GetBoolean()));
    }

    // @spec SITE-027 SITE-029
    [Fact]
    public async Task Manifest_HomeNetworksChangeEtagWithoutChangingRoleFiltering()
    {
        static DigitalFortressDetails WithRanges(string ranges)
        {
            var json = $$"""{"name":"Test Digital Fortress","description":"Manifest test","homeNetworkCidrs":{{ranges}}}""";
            var details = JsonSerializer.Deserialize<DigitalFortressDetails>(json, JsonSerializerOptions.Web)!;
            return details with { Sites = DigitalFortressDetails().Sites };
        }

        using var provider = new MutableDigitalFortressProvider(WithRanges("""["10.1.2.3/8","fd42::1/48"]"""));
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        using var firstRequest = AuthorizedRequest(CreateToken("media"));
        var first = await client.SendAsync(firstRequest);
        using var firstManifest = JsonDocument.Parse(await first.Content.ReadAsStringAsync());

        Assert.Equal(
            ["10.1.2.3/8", "fd42::1/48"],
            firstManifest.RootElement.GetProperty("homeNetworkCidrs").EnumerateArray().Select(entry => entry.GetString()));
        Assert.Equal(
            ["public", "media"],
            firstManifest.RootElement.GetProperty("sites").EnumerateArray().Select(site => site.GetProperty("id").GetString()));

        provider.Details = WithRanges("""["192.0.2.0/24"]""");
        using var nextRequest = AuthorizedRequest(CreateToken("media"));
        nextRequest.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        var changed = await client.SendAsync(nextRequest);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(first.Headers.ETag, changed.Headers.ETag);
        using var changedManifest = JsonDocument.Parse(await changed.Content.ReadAsStringAsync());
        Assert.Equal(["192.0.2.0/24"], changedManifest.RootElement.GetProperty("homeNetworkCidrs").EnumerateArray().Select(entry => entry.GetString()));
        Assert.Equal(
            ["public", "media"],
            changedManifest.RootElement.GetProperty("sites").EnumerateArray().Select(site => site.GetProperty("id").GetString()));
    }

    // @spec AUTH-015 SITE-017
    [Fact]
    public async Task Manifest_ReportsProviderFailureAsProblemDetails()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails())
        {
            Failure = new InvalidOperationException("provider unavailable")
        };
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        using var request = AuthorizedRequest(CreateToken("media"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(503, body.RootElement.GetProperty("status").GetInt32());
    }

    // @spec SITE-028
    [Fact]
    public async Task Manifest_InvalidFileHomeNetworksReturnProblemDetails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"digital-fortress-provider-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "manifest.json"),
                """{"name":"Digital Fortress","homeNetworkCidrs":["10.0.0.0/8","invalid"]}""");
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration["SITE_PATH"] = directory;
            builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile());
            using var host = builder.Build();
            var provider = host.Services.GetRequiredService<IDigitalFortressProvider>();
            using var factory = CreateFactory(provider);
            using var client = factory.CreateClient();
            using var request = AuthorizedRequest(CreateToken("media"));

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // @spec AUTH-023 UX-012
    [Fact]
    public async Task Manifest_ReportsDigitalFortressVersionOnEveryResponse()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var expected = factory.Services.GetRequiredService<DigitalFortressVersion>().Value;
        Assert.False(string.IsNullOrWhiteSpace(expected));
        Assert.DoesNotContain('+', expected);

        var unauthorized = await client.GetAsync("/api/manifest");
        using var okRequest = AuthorizedRequest(CreateToken("media"));
        var ok = await client.SendAsync(okRequest);
        using var notModifiedRequest = AuthorizedRequest(CreateToken("media"));
        notModifiedRequest.Headers.IfNoneMatch.Add(ok.Headers.ETag!);
        var notModified = await client.SendAsync(notModifiedRequest);
        provider.Failure = new InvalidOperationException("provider unavailable");
        using var failedRequest = AuthorizedRequest(CreateToken("media"));
        var failed = await client.SendAsync(failedRequest);

        foreach (var (response, status) in new[]
        {
            (unauthorized, HttpStatusCode.Unauthorized),
            (ok, HttpStatusCode.OK),
            (notModified, HttpStatusCode.NotModified),
            (failed, HttpStatusCode.ServiceUnavailable)
        })
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal([expected], response.Headers.GetValues("Digital-Fortress-Version"));
        }
    }

    // @spec AUTH-020 AUTH-022
    [Fact]
    public async Task NativeOidcMetadata_ExposesConfiguredPublicSettingsWithoutAuthentication()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(
            provider,
            nativeClientId: "digital-fortress-native",
            nativeScopes: "  openid \tgroups\n offline_access  ");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("/.well-known/digital-fortress-native-oidc");
        var json = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoCache);
        using var metadata = JsonDocument.Parse(json);
        Assert.Equal(Issuer, metadata.RootElement.GetProperty("issuer").GetString());
        Assert.Equal("digital-fortress-native", metadata.RootElement.GetProperty("clientId").GetString());
        Assert.Equal(Audience, metadata.RootElement.GetProperty("apiAudience").GetString());
        Assert.Equal(
            ["openid", "groups", "offline_access"],
            metadata.RootElement.GetProperty("scopes").EnumerateArray()
                .Select(scope => scope.GetString()!).ToArray());
        Assert.Equal(
            ["apiAudience", "clientId", "issuer", "scopes"],
            metadata.RootElement.EnumerateObject().Select(property => property.Name)
                .Order(StringComparer.Ordinal).ToArray());
    }

    // @spec AUTH-022
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\n ")]
    public async Task NativeOidcMetadata_UsesDefaultScopesWhenUnsetOrBlank(string? nativeScopes)
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider, nativeClientId: "digital-fortress-native", nativeScopes: nativeScopes);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/.well-known/digital-fortress-native-oidc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var metadata = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            ["openid", "groups"],
            metadata.RootElement.GetProperty("scopes").EnumerateArray()
                .Select(scope => scope.GetString()!).ToArray());
    }

    // @spec AUTH-021
    [Fact]
    public async Task NativeOidcMetadata_IsNotAvailableWithoutNativeClientConfiguration()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("/.well-known/digital-fortress-native-oidc");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // @spec AUTH-017 AUTH-018 AUTH-019 AUTH-036 SITE-019
    [Fact]
    public async Task OpenApi_IsAuthenticatedDevelopmentOnlyAndHasNoInteractiveUi()
    {
        using var developmentProvider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var developmentFactory = CreateFactory(developmentProvider);
        using var developmentClient = developmentFactory.CreateClient();
        using var anonymousClient = developmentFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var unauthorizedDocument = await anonymousClient.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedDocument.StatusCode);

        using var openApiRequest = AuthorizedRequest(CreateToken("media"));
        openApiRequest.RequestUri = new Uri("/openapi/v1.json", UriKind.Relative);

        var documentResponse = await developmentClient.SendAsync(openApiRequest);
        var documentJson = await documentResponse.Content.ReadAsStringAsync();
        Assert.True(documentResponse.StatusCode == HttpStatusCode.OK, documentJson);
        using var document = JsonDocument.Parse(documentJson);
        var paths = document.RootElement.GetProperty("paths");
        var operation = paths.GetProperty("/api/manifest").GetProperty("get");
        var responses = operation.GetProperty("responses");
        Assert.True(responses.TryGetProperty("200", out _));
        Assert.EndsWith(
            "/ClientManifest",
            responses.GetProperty("200").GetProperty("content").GetProperty("application/json")
                .GetProperty("schema").GetProperty("$ref").GetString());
        Assert.True(responses.TryGetProperty("304", out _));
        Assert.True(responses.TryGetProperty("401", out var unauthorized));
        Assert.True(responses.TryGetProperty("503", out var unavailable));
        Assert.True(unauthorized.GetProperty("content").TryGetProperty("application/problem+json", out _));
        Assert.True(unavailable.GetProperty("content").TryGetProperty("application/problem+json", out _));
        var components = document.RootElement.GetProperty("components");
        Assert.Contains("ClientManifest", components
            .GetProperty("schemas").EnumerateObject().Select(schema => schema.Name));
        Assert.Contains(
            components.GetProperty("securitySchemes").EnumerateObject(),
            scheme => scheme.Value.GetProperty("type").GetString() == "http" &&
                scheme.Value.GetProperty("scheme").GetString() == "bearer");
        Assert.True(operation.TryGetProperty("security", out var security));
        Assert.NotEmpty(security.EnumerateArray());
        // @spec AUTH-041
        Assert.Equal(
            ["/api/manifest", "/api/manifest/changes", "/api/profile", "/api/profile/changes", "/api/profile/sites", "/api/profile/migrations/hide-offline-apps"],
            paths.EnumerateObject().Select(path => path.Name).ToArray());
        var profileStream = paths.GetProperty("/api/profile/changes").GetProperty("get");
        Assert.NotEmpty(profileStream.GetProperty("security").EnumerateArray());
        var profileStreamResponse = profileStream.GetProperty("responses").GetProperty("200");
        Assert.True(profileStreamResponse.GetProperty("content").TryGetProperty("text/event-stream", out _));
        Assert.False(profileStreamResponse.TryGetProperty("headers", out var streamHeaders) &&
            streamHeaders.TryGetProperty("ETag", out _));
        Assert.True(profileStream.GetProperty("responses").TryGetProperty("401", out _));
        Assert.True(profileStream.GetProperty("responses").TryGetProperty("503", out _));

        using var productionProvider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var productionFactory = CreateFactory(productionProvider, "Production");
        using var productionClient = productionFactory.CreateClient();
        using var productionRequest = AuthorizedRequest(CreateToken("media"));
        productionRequest.RequestUri = new Uri("/openapi/v1.json", UriKind.Relative);
        var productionResponse = await productionClient.SendAsync(productionRequest);
        Assert.NotEqual("application/json", productionResponse.Content.Headers.ContentType?.MediaType);
    }

    // @spec AUTH-024 AUTH-025
    [Fact]
    public async Task Changes_RequiresBearerToken()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/manifest/changes");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
        Assert.Equal(0, provider.Calls);
    }

    // @spec AUTH-024 AUTH-026 AUTH-027
    [Fact]
    public async Task Changes_StreamsGenericChangeAndUnavailableEventsWithHeartbeats()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider, configureServices: services =>
            services.Configure<ManifestChangeStreamOptions>(options => options.HeartbeatInterval = TimeSpan.FromMilliseconds(100)));
        using var client = factory.CreateClient();
        using var request = AuthorizedRequest(CreateToken("media"));
        request.RequestUri = new Uri("/api/manifest/changes", UriKind.Relative);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        Assert.Equal("event: changed", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("data: changed", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        for (var heartbeat = 0; heartbeat < 3; heartbeat++)
        {
            Assert.Equal(": heartbeat", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        }

        provider.Failure = new DigitalFortressCatalogUnavailableException("down");
        provider.Signal();
        Assert.Equal("event: unavailable", await ReadEventAsync(reader, timeout.Token));
        provider.Failure = null;
        provider.Signal();
        Assert.Equal("event: changed", await ReadEventAsync(reader, timeout.Token));
    }

    // @spec AUTH-028
    [Fact]
    public async Task Changes_ClosesWhenBearerTokenExpires()
    {
        using var provider = new MutableDigitalFortressProvider(DigitalFortressDetails());
        using var factory = CreateFactory(provider);
        using var client = factory.CreateClient();
        using var request = AuthorizedRequest(CreateToken("media", expires: DateTime.UtcNow.AddSeconds(2)));
        request.RequestUri = new Uri("/api/manifest/changes", UriKind.Relative);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("event: changed\n", body);
    }

    private static async Task<string?> ReadEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                return line;
            }
        }
        return null;
    }

    private static WebApplicationFactory<Program> CreateFactory(
        IDigitalFortressProvider provider,
        string environment = "Development",
        string? nativeClientId = null,
        string? nativeScopes = null,
        Action<IServiceCollection>? configureServices = null)
    {
        return new ManifestWebApplicationFactory(provider, SigningKey, environment, nativeClientId, nativeScopes, configureServices);
    }

    private static HttpRequestMessage AuthorizedRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/manifest");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static string CreateToken(
        string role,
        string audience = Audience,
        string issuer = Issuer,
        DateTime? expires = null,
        SymmetricSecurityKey? signingKey = null)
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "test-user",
                ["groups"] = new[] { role }
            },
            SigningCredentials = new SigningCredentials(signingKey ?? SigningKey, SecurityAlgorithms.HmacSha256)
        });
        return token;
    }

    private static DigitalFortressDetails DigitalFortressDetails(string name = "Test Digital Fortress") => new(name)
    {
        Description = "Manifest test",
        Sites =
        [
            new SiteInfo { Id = "public", Name = "Public" },
            new SiteInfo { Id = "media", Name = "Media", Roles = ["media"], IsPrivate = true, IsInternal = true },
            new SiteInfo { Id = "admin", Name = "Admin", Roles = ["admin"] }
        ]
    };

    private sealed class ManifestWebApplicationFactory(
        IDigitalFortressProvider provider,
        SymmetricSecurityKey signingKey,
        string environment,
        string? nativeClientId,
        string? nativeScopes,
        Action<IServiceCollection>? configureServices) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Oidc:Authority", Issuer);
            builder.UseSetting("Oidc:ClientId", "digital-fortress-web");
            builder.UseSetting("Oidc:ClientSecret", "test-secret");
            builder.UseSetting("Oidc:ApiAudience", Audience);
            if (nativeClientId is not null)
            {
                builder.UseSetting("Oidc:NativeClientId", nativeClientId);
            }
            if (nativeScopes is not null)
            {
                builder.UseSetting("Oidc:NativeScopes", nativeScopes);
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDigitalFortressProvider>();
                services.AddSingleton<IDigitalFortressProvider>(provider);
                configureServices?.Invoke(services);
                services.PostConfigure<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = AuthenticationScheme;
                    options.DefaultChallengeScheme = AuthenticationScheme;
                });
                var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                configuration.SigningKeys.Add(signingKey);
                services.PostConfigure<JwtBearerOptions>(AuthenticationScheme, options =>
                {
                    options.ConfigurationManager =
                        new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            });
        }
    }

    private sealed class MutableDigitalFortressProvider(DigitalFortressDetails details) : IDigitalFortressProvider, IDisposable
    {
        private int _calls;
        private CancellationTokenSource _changes = new();

        public IChangeToken GetChangeToken() => new CancellationChangeToken(Volatile.Read(ref _changes).Token);

        public void Signal() => Interlocked.Exchange(ref _changes, new CancellationTokenSource()).Cancel();

        public DigitalFortressDetails Details { get; set; } = details;

        public Exception? Failure { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (Failure is not null)
            {
                return ValueTask.FromException<DigitalFortressDetails>(Failure);
            }

            return ValueTask.FromResult(Details);
        }

        public void Dispose()
        {
        }
    }
}
