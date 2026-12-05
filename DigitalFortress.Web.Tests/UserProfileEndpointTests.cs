using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalFortress.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class UserProfileEndpointTests
{
    // @spec AUTH-038 AUTH-039
    [Fact]
    public async Task ProfileChangesRequiresBearerAndValidatedAccount()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();

        using var anonymous = await client.GetAsync("/api/profile/changes");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains(anonymous.Headers.WwwAuthenticate, value => value.Scheme == "Bearer");
        Assert.True(anonymous.Headers.CacheControl?.NoStore);

        var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = new AuthenticationTicket(Principal("alice"), CookieAuthenticationDefaults.AuthenticationScheme);
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        cookieRequest.Headers.Add("Cookie", $"digital-fortress.session={cookieOptions.TicketDataFormat.Protect(ticket)}");
        using var cookie = await client.SendAsync(cookieRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, cookie.StatusCode);

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        invalidRequest.Headers.Authorization = new("Bearer", Token(null));
        using var invalid = await client.SendAsync(invalidRequest);
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);

        using var expiredRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        expiredRequest.Headers.Authorization = new("Bearer", Token("alice", expires: DateTime.UtcNow.AddSeconds(-1)));
        using var expired = await client.SendAsync(expiredRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    // @spec AUTH-038 AUTH-039 AUTH-040 SITE-045 SITE-047
    [Fact]
    public async Task ProfileChangesArePrivateAndDoNotInvalidateOtherAccountsOrTheCatalog()
    {
        using var source = new TestCatalog();
        using var factory = new ProfileFactory(catalog: source);
        factory.Notifications.SetAvailable(true);
        using var client = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var aliceRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes?subject=bob&instanceId=other");
        aliceRequest.Headers.Authorization = new("Bearer", Token("alice"));
        using var aliceResponse = await client.SendAsync(aliceRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, aliceResponse.StatusCode);
        Assert.Equal("text/event-stream", aliceResponse.Content.Headers.ContentType?.MediaType);
        Assert.True(aliceResponse.Headers.CacheControl?.Private);
        Assert.True(aliceResponse.Headers.CacheControl?.NoStore);
        Assert.Equal("no", aliceResponse.Headers.GetValues("X-Accel-Buffering").Single());
        using var alice = new StreamReader(await aliceResponse.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: changed", await alice.ReadLineAsync(timeout.Token));
        Assert.Equal("data: changed", await alice.ReadLineAsync(timeout.Token));
        Assert.Equal("", await alice.ReadLineAsync(timeout.Token));

        using var bobRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        bobRequest.Headers.Authorization = new("Bearer", Token("bob"));
        using var bobResponse = await client.SendAsync(bobRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var bob = new StreamReader(await bobResponse.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: changed", await ReadEvent(bob, timeout.Token));

        using var catalogRequest = new HttpRequestMessage(HttpMethod.Get, "/api/manifest/changes");
        catalogRequest.Headers.Authorization = new("Bearer", Token("alice"));
        using var catalogResponse = await client.SendAsync(catalogRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var catalog = new StreamReader(await catalogResponse.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: changed", await ReadEvent(catalog, timeout.Token));

        var initial = await Send(client, HttpMethod.Get);
        var saved = await Send(client, HttpMethod.Patch, """{"settings":{"hideOfflineApps":true}}""", Tag(initial));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var resourceName = factory.Resources.Resources.Keys.Single().Split('/')[1];
        factory.Notifications.Notify(resourceName);
        Assert.Equal("event: changed", await ReadEvent(alice, timeout.Token));
        var bobNext = ReadEvent(bob, timeout.Token);
        var catalogNext = ReadEvent(catalog, timeout.Token);
        await AssertPending(bobNext);
        await AssertPending(catalogNext);

        factory.Notifications.SetAvailable(false);
        Assert.Equal("event: unavailable", await ReadEvent(alice, timeout.Token));
        Assert.Equal("event: unavailable", await bobNext);
        await AssertPending(catalogNext);
        factory.Notifications.SetAvailable(true);
        Assert.Equal("event: changed", await ReadEvent(alice, timeout.Token));
        Assert.Equal("event: changed", await ReadEvent(bob, timeout.Token));

        source.SetUnavailable();
        Assert.Equal("event: unavailable", await catalogNext);
        using var noProfileOutage = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadEvent(alice, noProfileOutage.Token));
    }

    // @spec AUTH-038 AUTH-039 SITE-047
    [Fact]
    public async Task ProfileChangesReportsMonitorRecoveryAndExpiresWithTheBearerToken()
    {
        using var factory = new ProfileFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<JwtBearerOptions>(ClientManifestEndpointExtensions.AuthenticationScheme, options =>
                options.Events.OnTokenValidated = context =>
                {
                    context.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5);
                    return Task.CompletedTask;
                })));
        using var client = configured.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        request.Headers.Authorization = new("Bearer", Token("alice", expires: DateTime.UtcNow.AddSeconds(3)));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: unavailable", await ReadEvent(reader, timeout.Token));
        factory.Notifications.SetAvailable(true);
        Assert.Equal("event: changed", await ReadEvent(reader, timeout.Token));
        Assert.Null(await ReadEvent(reader, timeout.Token));

        using var unconfigured = new ProfileFactory(instance: "");
        using var unconfiguredClient = unconfigured.CreateClient();
        using var failedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        failedRequest.Headers.Authorization = new("Bearer", Token("alice"));
        using var failed = await unconfiguredClient.SendAsync(failedRequest, timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal("application/problem+json", failed.Content.Headers.ContentType?.MediaType);
    }

    // @spec AUTH-039
    [Fact]
    public async Task ProfileChangesClosesWhenTheHostStops()
    {
        using var factory = new ProfileFactory();
        factory.Notifications.SetAvailable(true);
        using var client = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        request.Headers.Authorization = new("Bearer", Token("alice"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: changed", await ReadEvent(reader, timeout.Token));
        factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Null(await ReadEvent(reader, timeout.Token));
    }

    // @spec AUTH-039
    [Fact]
    public async Task ProfileChangesSendsHeartbeatCommentsWithoutInvalidations()
    {
        using var factory = new ProfileFactory();
        factory.Notifications.SetAvailable(true);
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<UserProfileChangeStreamOptions>(options => options.HeartbeatInterval = TimeSpan.FromMilliseconds(50))));
        using var client = configured.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile/changes");
        request.Headers.Authorization = new("Bearer", Token("alice"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: changed", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("data: changed", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        for (var index = 0; index < 3; index++)
        {
            Assert.Equal(": heartbeat", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        }
    }

    // @spec CLIENT-099 CLIENT-111 CLIENT-107 AUTH-031 AUTH-032 UX-028
    [Fact]
    public async Task BrowserAndNativeProfileApiSharePreferencesAndResolveStaleWrites()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var browser = new BrowserOfflinePreference(
            scope.ServiceProvider.GetRequiredService<UserProfileService>(),
            new BrowserOfflinePreferenceTests.MigrationStorage(),
            NullLogger<BrowserOfflinePreference>.Instance);
        var nativeInitial = await Send(client, HttpMethod.Get);
        await browser.RefreshAsync(Principal("alice"));
        await browser.SaveAsync(true);

        var stale = await Send(client, HttpMethod.Patch, """{"settings":{"hideOfflineApps":false}}""", Tag(nativeInitial));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var nativeLatest = await Send(client, HttpMethod.Get);
        Assert.True((await Body(nativeLatest))["settings"]!["hideOfflineApps"]!.GetValue<bool>());
        var saved = await Send(client, HttpMethod.Patch, """{"settings":{"hideOfflineApps":false}}""", Tag(nativeLatest));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        await browser.RefreshAsync(Principal("alice"));
        Assert.False(browser.Value);

        var skipped = await Send(client, HttpMethod.Post,
            """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":true}""",
            Tag(saved), path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal("skipped", (await Body(skipped))["outcome"]!.GetValue<string>());
        var site = await Send(client, HttpMethod.Post,
            """{"name":"Site","url":"https://site.test","categories":["\u0130","i\u0307","\u017f","S","\u0131","I"]}""",
            Tag(skipped), path: "/api/profile/sites", media: "application/json");
        Assert.Equal(HttpStatusCode.Created, site.StatusCode);
        Assert.Equal(6, (await Body(site))["categories"]!.AsArray().Count);
    }

    // @spec AUTH-029 AUTH-030 AUTH-031 AUTH-037
    [Fact]
    public async Task ProfileRequiresBearerAndScopesAbsentValidatorsToAccountAndInstance()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var anonymous = await client.GetAsync("/api/profile");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains(anonymous.Headers.WwwAuthenticate, value => value.Scheme == "Bearer");
        Assert.True(anonymous.Headers.CacheControl?.NoStore);

        var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = new AuthenticationTicket(Principal("alice"), CookieAuthenticationDefaults.AuthenticationScheme);
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
        cookieRequest.Headers.Add("Cookie", $"digital-fortress.session={cookieOptions.TicketDataFormat.Protect(ticket)}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(cookieRequest)).StatusCode);

        var alice = await Send(client, HttpMethod.Get);
        var bob = await Send(client, HttpMethod.Get, subject: "bob");
        Assert.NotEqual(alice.Headers.ETag, bob.Headers.ETag);
        Assert.Equal(alice.Headers.ETag, (await Send(client, HttpMethod.Get)).Headers.ETag);
        Assert.True(alice.Headers.CacheControl?.Private);
        Assert.True(alice.Headers.CacheControl?.NoStore);
        var body = await Body(alice);
        Assert.Equal(1, body["schemaVersion"]!.GetValue<int>());
        Assert.Equal("instance-a", body["instanceId"]!.GetValue<string>());
        Assert.Empty(body["settings"]!.AsObject());
        Assert.Empty(factory.Resources.Resources);

        using var other = new ProfileFactory(factory.Resources, "instance-b");
        using var otherClient = other.CreateClient();
        Assert.NotEqual(alice.Headers.ETag, (await Send(otherClient, HttpMethod.Get)).Headers.ETag);
        foreach (var token in new[] { Token("alice", "wrong-audience"), Token("alice", issuer: "https://other.test"), Token(null) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
            request.Headers.Authorization = new("Bearer", token);
            var invalid = await client.SendAsync(request);
            Assert.Contains(invalid.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        }
    }

    // @spec AUTH-032 AUTH-033 SITE-041 SITE-042
    [Theory]
    [InlineData(null, 428)]
    [InlineData("*", 400)]
    [InlineData("W/\"tag\"", 400)]
    [InlineData("\"one\", \"two\"", 400)]
    [InlineData("unquoted", 400)]
    [InlineData("\"stale\"", 412)]
    public async Task AllWritesRequireSpecificStrongCurrentPreconditions(string? tag, int status)
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        foreach (var (method, path, json, media) in new[]
        {
            (HttpMethod.Patch, "/api/profile", "{}", "application/merge-patch+json"),
            (HttpMethod.Post, "/api/profile/sites", """{"name":"Site","url":"https://site.test"}""", "application/json"),
            (HttpMethod.Post, "/api/profile/migrations/hide-offline-apps",
                """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":false}""", "application/json"),
            (HttpMethod.Delete, "/api/profile", (string?)null, "application/json")
        })
        {
            var response = await Send(client, method, json, tag, path: path, media: media);
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.Empty(factory.Resources.Resources);
    }

    // @spec AUTH-031 AUTH-032 AUTH-033 SITE-038 SITE-039 SITE-041 SITE-043
    [Fact]
    public async Task SitesHaveIndependentIdsAndMergePatchPreservesOmissionsRemovesNullsAndReplacesArrays()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        var create = await Send(client, HttpMethod.Post,
            """{"name":" NAS ","url":" https://nas.test ","description":" Notes ","icon":"bi bi-globe","categories":[" Home ","home","Tools"]}""",
            Tag(initial), path: "/api/profile/sites", media: "application/json");
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var site = await Body(create);
        var id = site["id"]!.GetValue<string>();
        Assert.True(Guid.TryParseExact(id, "D", out _));
        Assert.Equal("NAS", site["name"]!.GetValue<string>());
        Assert.Equal("https://nas.test", site["url"]!.GetValue<string>());
        Assert.Equal(new[] { "Home", "Tools" }, site["categories"]!.AsArray().Select(n => n!.GetValue<string>()));
        var second = await Send(client, HttpMethod.Post,
            """{"name":"Same URL","url":"https://nas.test"}""", Tag(create),
            path: "/api/profile/sites", media: "application/json");
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var secondId = (await Body(second))["id"]!.GetValue<string>();
        Assert.NotEqual(id, secondId);

        var patch = await Send(client, HttpMethod.Patch,
            """{"settings":{"hideOfflineApps":false},"sites":{"SITE_ID":{"description":null,"categories":["New"]}}}""".Replace("SITE_ID", id), Tag(second));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var profile = await Body(patch);
        Assert.False(profile["settings"]!["hideOfflineApps"]!.GetValue<bool>());
        Assert.Equal("NAS", profile["sites"]![id]!["name"]!.GetValue<string>());
        Assert.Null(profile["sites"]![id]!["description"]);
        Assert.Single(profile["sites"]![id]!["categories"]!.AsArray());
        Assert.NotNull(profile["sites"]![secondId]);
        var remove = await Send(client, HttpMethod.Patch,
            """{"settings":{"hideOfflineApps":null},"sites":{"SITE_ID":null}}""".Replace("SITE_ID", id), Tag(patch));
        var removed = await Body(remove);
        Assert.Empty(removed["settings"]!.AsObject());
        Assert.Null(removed["sites"]![id]);
        Assert.NotNull(removed["sites"]![secondId]);
        Assert.Equal(HttpStatusCode.PreconditionFailed,
            (await Send(client, HttpMethod.Patch, "{}", Tag(patch))).StatusCode);
        Assert.Empty((await Body(await Send(client, HttpMethod.Get, subject: "bob")))["sites"]!.AsObject());
    }

    // @spec AUTH-033
    [Fact]
    public async Task SiteCreationTreatsNullOptionalFieldsAsOmitted()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        var create = await Send(client, HttpMethod.Post,
            """{"name":"NAS","url":"https://nas.test","description":null,"icon":null,"categories":null}""",
            Tag(initial), path: "/api/profile/sites", media: "application/json");
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var site = await Body(create);
        Assert.Equal(new[] { "id", "name", "url" }, site.AsObject().Select(p => p.Key).Order());
        var nullName = await Send(client, HttpMethod.Post,
            """{"name":null,"url":"https://nas.test"}""", Tag(create),
            path: "/api/profile/sites", media: "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, nullName.StatusCode);
    }

    // @spec AUTH-032 AUTH-035 SITE-039 SITE-041
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"settings":{},"settings":{}}""")]
    [InlineData("""{"settings":{"hideOfflineApps":true,"hideOfflineApps":false}}""")]
    [InlineData("""{"instanceId":null}""")]
    [InlineData("""{"schemaVersion":null}""")]
    [InlineData("""{"unknown":null}""")]
    [InlineData("""{"settings":{"unknown":null}}""")]
    [InlineData("""{"settings":{"hideOfflineApps":"false"}}""")]
    [InlineData("""{"settings":[]}""")]
    public async Task InvalidPatchesFailBeforePersistence(string json)
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        var invalid = await Send(client, HttpMethod.Patch, json, Tag(initial));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(factory.Resources.Resources);
    }

    // @spec AUTH-035 SITE-039 SITE-041
    [Fact]
    public async Task InvalidSitesMediaTypesAndOversizedBodiesFailExplicitly()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        foreach (var json in new[]
        {
            """{"name":" ","url":"https://site.test"}""",
            """{"name":"Site","url":"javascript:alert(1)"}""",
            """{"name":"Site","url":"https://user:password@site.test"}""",
            """{"name":"Site","url":"https://site.test","roles":null}""",
            """{"name":"Site","url":"https://site.test","id":null}""",
            """{"name":"Site","url":"https://site.test","icon":"bi bi-globe extra"}""",
            """{"name":"Site","url":"https://site.test","categories":[" "]}""",
            """{"name":"Site","name":"Other","url":"https://site.test"}""",
            JsonSerializer.Serialize(new { name = new string('x', 121), url = "https://site.test" }),
            JsonSerializer.Serialize(new { name = "Site", url = "https://site.test", description = new string('x', 2001) }),
            JsonSerializer.Serialize(new { name = "Site", url = "https://site.test", categories = Enumerable.Range(0, 21).Select(i => i.ToString()) })
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(client, HttpMethod.Post, json, Tag(initial),
                path: "/api/profile/sites", media: "application/json")).StatusCode);
        }
        var unsupported = await Send(client, HttpMethod.Patch, "{}", Tag(initial), media: "application/json");
        Assert.True(unsupported.StatusCode == HttpStatusCode.UnsupportedMediaType,
            await unsupported.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await Send(client, HttpMethod.Patch, new string(' ', 256 * 1024 + 1), Tag(initial))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Send(client, HttpMethod.Patch,
                """{"sites":{"123e4567-e89b-42d3-a456-426614174000":null}}""", Tag(initial))).StatusCode);
        Assert.Empty(factory.Resources.Resources);
    }

    // @spec AUTH-033 AUTH-034 SITE-042 SITE-044
    [Fact]
    public async Task FirstMigrationImportsFalseReplaysBeforeStaleCheckAndResetPreventsReimport()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        const string migration = """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":false}""";
        var imported = await Send(client, HttpMethod.Post, migration, Tag(initial),
            path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        var result = await Body(imported);
        Assert.Equal("imported", result["outcome"]!.GetValue<string>());
        Assert.False(result["profile"]!["settings"]!["hideOfflineApps"]!.GetValue<bool>());
        var reset = await Send(client, HttpMethod.Delete, tag: Tag(imported));
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Empty(await reset.Content.ReadAsByteArrayAsync());
        Assert.NotEqual(Tag(initial), Tag(reset));
        var replay = await Send(client, HttpMethod.Post, migration, Tag(initial),
            path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal("imported", (await Body(replay))["outcome"]!.GetValue<string>());
        Assert.Empty((await Body(replay))["profile"]!["settings"]!.AsObject());
        Assert.Equal(Tag(reset), Tag(replay));
        var reused = await Send(client, HttpMethod.Post, migration.Replace("false", "true"), Tag(initial),
            path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        var skipped = await Send(client, HttpMethod.Post,
            migration.Replace("174000", "174001").Replace("false", "true"), Tag(reset),
            path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal("skipped", (await Body(skipped))["outcome"]!.GetValue<string>());
        Assert.Empty((await Body(skipped))["profile"]!["settings"]!.AsObject());
    }

    // @spec AUTH-034 SITE-044
    [Theory]
    [InlineData("""{"settings":{"hideOfflineApps":false}}""")]
    [InlineData("""{"settings":{"hideOfflineApps":null}}""")]
    [InlineData("""{"settings":null}""")]
    public async Task ExplicitPreferenceOrRemovalWinsOverLegacyImport(string patch)
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        var edited = await Send(client, HttpMethod.Patch, patch, Tag(initial));
        var migrated = await Send(client, HttpMethod.Post,
            """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":true}""",
            Tag(edited), path: "/api/profile/migrations/hide-offline-apps", media: "application/json");
        Assert.Equal("skipped", (await Body(migrated))["outcome"]!.GetValue<string>());
        Assert.NotEqual(true, (await Body(migrated))["profile"]!["settings"]!["hideOfflineApps"]?.GetValue<bool>());
    }

    // @spec AUTH-032 SITE-042
    [Fact]
    public async Task ConcurrentFirstWritesAndUpdatesHaveOneWinner()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        var writes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Send(client, HttpMethod.Patch, """{"settings":{"hideOfflineApps":true}}""", Tag(initial))));
        Assert.Single(writes, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(writes, r => r.StatusCode == HttpStatusCode.PreconditionFailed);
        var tag = Tag(writes.Single(r => r.StatusCode == HttpStatusCode.OK));
        writes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Send(client, HttpMethod.Patch, """{"settings":{"hideOfflineApps":false}}""", tag)));
        Assert.Single(writes, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(writes, r => r.StatusCode == HttpStatusCode.PreconditionFailed);
    }

    // @spec AUTH-035 SITE-041
    [Fact]
    public async Task StorageFailuresAndFutureSchemasNeverBecomeEmptySuccess()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        factory.Resources.Failure = new UserProfileUnavailableException("Storage unavailable");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, HttpMethod.Get)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await Send(client, HttpMethod.Patch, "{}", Tag(initial))).StatusCode);
        factory.Resources.Failure = null;
        await Send(client, HttpMethod.Patch, "{}", Tag(initial));
        factory.Resources.Resources.Values.Single()["spec"]!["profile"]!["schemaVersion"] = 2;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, HttpMethod.Get)).StatusCode);
        Assert.Equal(2, factory.Resources.Resources.Values.Single()["spec"]!["profile"]!["schemaVersion"]!.GetValue<int>());
    }

    // @spec AUTH-036
    [Fact]
    public async Task DevelopmentOpenApiDocumentsProfileContractAndBearerSecurity()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/openapi/v1.json");
        request.Headers.Add("Cookie", $"digital-fortress.session={options.TicketDataFormat.Protect(
            new AuthenticationTicket(Principal("alice"), CookieAuthenticationDefaults.AuthenticationScheme))}");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = await Body(response);
        foreach (var path in new[] { "/api/profile", "/api/profile/sites", "/api/profile/migrations/hide-offline-apps" })
        {
            foreach (var (method, value) in document["paths"]![path]!.AsObject())
            {
                var operation = value!.AsObject();
                Assert.NotNull(operation["security"]![0]!["Bearer"]);
                Assert.NotNull(operation["responses"]!["401"]);
                if (method != "get")
                {
                    Assert.Contains(operation["parameters"]!.AsArray(), p =>
                        p!["name"]!.GetValue<string>() == "If-Match" && p["required"]!.GetValue<bool>());
                    var success = operation["responses"]!.AsObject().Single(pair => pair.Key.StartsWith('2')).Value!;
                    Assert.NotNull(success["headers"]!["ETag"]);
                }
                if (operation["requestBody"] is { } requestBody)
                    Assert.DoesNotContain("*/*", requestBody["content"]!.AsObject().Select(pair => pair.Key));
            }
        }
        Assert.NotNull(document["paths"]!["/api/manifest"]);
    }

    // @spec AUTH-034 AUTH-035 SITE-044
    [Fact]
    public async Task InvalidMigrationBodiesNeverCreateStateAndConcurrentIdenticalRetriesReturnOneOutcome()
    {
        using var factory = new ProfileFactory();
        using var client = factory.CreateClient();
        var initial = await Send(client, HttpMethod.Get);
        foreach (var json in new[]
        {
            "{}",
            """{"idempotencyId":"not-a-uuid","hideOfflineApps":false}""",
            """{"idempotencyId":"00000000-0000-0000-0000-000000000000","hideOfflineApps":false}""",
            """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":null}""",
            """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":false,"extra":null}"""
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(client, HttpMethod.Post, json, Tag(initial),
                path: "/api/profile/migrations/hide-offline-apps", media: "application/json")).StatusCode);
        Assert.Empty(factory.Resources.Resources);
        const string migration = """{"idempotencyId":"123e4567-e89b-42d3-a456-426614174000","hideOfflineApps":false}""";
        var retries = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Send(client, HttpMethod.Post, migration,
            Tag(initial), path: "/api/profile/migrations/hide-offline-apps", media: "application/json")));
        foreach (var result in retries)
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("imported", (await Body(result))["outcome"]!.GetValue<string>());
        }
        Assert.Equal(Tag(retries[0]), Tag(retries[1]));
        Assert.Single(factory.Resources.Resources.Values.Single()["spec"]!["migrationState"]!["hideOfflineAppsOperations"]!.AsObject());
    }

    internal static ClaimsPrincipal Principal(string subject) => new(new ClaimsIdentity(
        [new Claim("iss", "https://identity.test"), new Claim("sub", subject)], "validated"));

    // @spec AUTH-029 AUTH-032 SITE-039 SITE-041
    [Fact]
    public async Task InProcessServiceUsesSameValidationAndPreservesCompatibleUnknownAndUntouchedData()
    {
        using var factory = new ProfileFactory();
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IUserProfileProvider>();
        var service = scope.ServiceProvider.GetRequiredService<UserProfileService>();
        var profile = JsonNode.Parse("""{"schemaVersion":1,"settings":{},"sites":{"123e4567-e89b-42d3-a456-426614174000":{"name":" Untouched ","url":"https://site.test"}},"extension":{"newer":"preserved"}}""")!;
        await provider.CreateAsync(new("https://identity.test", "alice"), JsonSerializer.SerializeToElement(profile));
        var initial = await service.GetAsync(Principal("alice"));
        var saved = await service.PatchAsync(Principal("alice"), initial.ETag,
            JsonSerializer.SerializeToElement(new { settings = new { hideOfflineApps = false } }));
        Assert.Equal(" Untouched ", saved.Profile.GetProperty("sites")
            .GetProperty("123e4567-e89b-42d3-a456-426614174000").GetProperty("name").GetString());
        Assert.Equal("preserved", saved.Profile.GetProperty("extension").GetProperty("newer").GetString());
        var invalid = await Assert.ThrowsAsync<UserProfileRequestException>(() =>
            service.PatchAsync(Principal("alice"), saved.ETag, JsonSerializer.SerializeToElement(new { instanceId = "other" })));
        Assert.Equal(400, invalid.StatusCode);
        var unauthenticated = await Assert.ThrowsAsync<UserProfileRequestException>(() => service.GetAsync(new ClaimsPrincipal()));
        Assert.Equal(401, unauthenticated.StatusCode);
        var otherIssuer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("iss", "https://other.test"), new Claim("sub", "alice"), new Claim("email", "same@example.test")], "validated"));
        Assert.Empty((await service.GetAsync(otherIssuer)).Profile.GetProperty("sites").EnumerateObject());
    }

    // @spec AUTH-029
    [Fact]
    public async Task OidcSignInPrincipalRetainsIssuerForProfileOperations()
    {
        using var factory = new ProfileFactory();
        var oidc = factory.Services.GetRequiredService<IOptionsMonitor<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>>()
            .Get(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectDefaults.AuthenticationScheme);
        var handler = new JsonWebTokenHandler { MapInboundClaims = oidc.MapInboundClaims };
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://identity.test",
            Claims = new Dictionary<string, object> { ["sub"] = "alice" },
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)
        });
        var validation = oidc.TokenValidationParameters.Clone();
        validation.IssuerSigningKey = Key;
        validation.ValidIssuer = "https://identity.test";
        validation.ValidateAudience = false;
        var result = await handler.ValidateTokenAsync(token, validation);
        Assert.True(result.IsValid, result.Exception?.ToString());
        // Mirror OpenIdConnectHandler, which runs claim actions when userinfo is not fetched.
        using var userInfo = JsonDocument.Parse("{}");
        foreach (var action in oidc.ClaimActions)
            action.Run(userInfo.RootElement, result.ClaimsIdentity, "https://identity.test");

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<UserProfileService>();
        var snapshot = await service.GetAsync(new ClaimsPrincipal(result.ClaimsIdentity));
        Assert.Equal("instance-a", snapshot.Profile.GetProperty("instanceId").GetString());
    }

    // @spec SITE-039 SITE-041 SITE-043
    [Fact]
    public async Task CompleteRepresentationHonorsExactByteAndSiteCountLimits()
    {
        using var factory = new ProfileFactory();
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IUserProfileProvider>();
        var service = scope.ServiceProvider.GetRequiredService<UserProfileService>();
        var profile = JsonNode.Parse("""{"schemaVersion":1,"settings":{},"sites":{},"extension":""}""")!.AsObject();
        var wire = profile.DeepClone().AsObject();
        wire["instanceId"] = "instance-a";
        profile["extension"] = new string('x', 256 * 1024 - JsonSerializer.SerializeToUtf8Bytes(wire).Length);
        await provider.CreateAsync(new("https://identity.test", "alice"), JsonSerializer.SerializeToElement(profile));
        var initial = await service.GetAsync(Principal("alice"));
        Assert.Equal(256 * 1024, JsonSerializer.SerializeToUtf8Bytes(initial.Profile).Length);
        using var empty = JsonDocument.Parse("{}");
        var saved = await service.PatchAsync(Principal("alice"), initial.ETag, empty.RootElement);
        Assert.Equal(initial.Profile.GetProperty("extension").GetString(), saved.Profile.GetProperty("extension").GetString());
        var tooLarge = await Assert.ThrowsAsync<UserProfileRequestException>(() =>
            service.PatchAsync(Principal("alice"), saved.ETag, JsonSerializer.SerializeToElement(new { settings = new { hideOfflineApps = true } })));
        Assert.Equal(400, tooLarge.StatusCode);
        Assert.Equal(saved.ETag, (await service.GetAsync(Principal("alice"))).ETag);
        var sites = new JsonObject();
        for (var i = 0; i < 100; i++)
            sites[Guid.NewGuid().ToString("D")] = new JsonObject { ["name"] = "Same URL", ["url"] = "https://site.test" };
        profile["extension"] = "";
        profile["sites"] = sites;
        await provider.CreateAsync(new("https://identity.test", "bob"), JsonSerializer.SerializeToElement(profile));
        var full = await service.GetAsync(Principal("bob"));
        using var site = JsonDocument.Parse("""{"name":"Extra","url":"https://site.test"}""");
        var tooMany = await Assert.ThrowsAsync<UserProfileRequestException>(() =>
            service.CreateSiteAsync(Principal("bob"), full.ETag, site.RootElement));
        Assert.Equal(400, tooMany.StatusCode);
        // A stored profile at the limit without the server-owned instanceId would exceed it on read.
        var stored = JsonNode.Parse("""{"schemaVersion":1,"settings":{},"sites":{},"extension":""}""")!.AsObject();
        stored["extension"] = new string('x', 256 * 1024 - JsonSerializer.SerializeToUtf8Bytes(stored).Length);
        await provider.CreateAsync(new("https://identity.test", "carol"), JsonSerializer.SerializeToElement(stored));
        await Assert.ThrowsAsync<UserProfileDataException>(() => service.GetAsync(Principal("carol")));
        Assert.Equal(100, (await service.GetAsync(Principal("bob"))).Profile.GetProperty("sites").EnumerateObject().Count());
    }

    private static readonly SymmetricSecurityKey Key = new(RandomNumberGenerator.GetBytes(32));

    private static string Token(string? subject, string audience = "digital-fortress-api",
        string issuer = "https://identity.test", DateTime? expires = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer, Audience = audience, Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            Claims = subject is null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["sub"] = subject },
            SigningCredentials = new(Key, SecurityAlgorithms.HmacSha256)
        });

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string? json = null,
        string? tag = null, string subject = "alice", string path = "/api/profile",
        string media = "application/merge-patch+json")
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", Token(subject));
        if (tag is not null) request.Headers.TryAddWithoutValidation("If-Match", tag);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, media);
        return await client.SendAsync(request);
    }

    private static string Tag(HttpResponseMessage response) => Assert.IsType<EntityTagHeaderValue>(response.Headers.ETag).ToString();
    private static async Task<JsonObject> Body(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    private static async Task<string?> ReadEvent(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
            if (line.StartsWith("event: ", StringComparison.Ordinal)) return line;
        return null;
    }
    private static async Task AssertPending(Task task) =>
        Assert.NotSame(task, await Task.WhenAny(task, Task.Delay(350)));

    private sealed class ProfileFactory(ProfileResources? resources = null, string instance = "instance-a", TestCatalog? catalog = null)
        : WebApplicationFactory<Program>
    {
        public ProfileResources Resources { get; } = resources ?? new();
        public UserProfileChangeHub Notifications { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Oidc:Authority", "https://identity.test");
            builder.UseSetting("Oidc:ClientId", "digital-fortress-web");
            builder.UseSetting("Oidc:ClientSecret", "test-secret");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IUserProfileProvider>();
                services.RemoveAll<UserProfileStoreOptions>();
                var options = new UserProfileStoreOptions { InstanceId = instance, Namespace = "profiles" };
                services.AddSingleton(options);
                services.AddSingleton<IUserProfileProvider>(new KubernetesUserProfileProvider(options, Resources, Notifications));
                if (catalog is not null)
                {
                    services.RemoveAll<IDigitalFortressProvider>();
                    services.AddSingleton<IDigitalFortressProvider>(catalog);
                }
                services.PostConfigure<JwtBearerOptions>(ClientManifestEndpointExtensions.AuthenticationScheme, options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = "https://identity.test" };
                    configuration.SigningKeys.Add(Key);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            });
        }
    }

    private sealed class TestCatalog : IDigitalFortressProvider, IDisposable
    {
        private CancellationTokenSource _changes = new();
        private bool _unavailable;

        public IChangeToken GetChangeToken() => new CancellationChangeToken(_changes.Token);
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            _unavailable
                ? ValueTask.FromException<DigitalFortressDetails>(new DigitalFortressCatalogUnavailableException("Catalog unavailable."))
                : ValueTask.FromResult(new DigitalFortressDetails("Test"));

        public void SetUnavailable()
        {
            _unavailable = true;
            using var previous = Interlocked.Exchange(ref _changes, new CancellationTokenSource());
            previous.Cancel();
        }

        public void Dispose() => _changes.Dispose();
    }

    private sealed class ProfileResources : IUserProfileResourceClient
    {
        public Dictionary<string, JsonObject> Resources { get; } = new();
        public Exception? Failure { get; set; }
        private readonly object _gate = new();
        public Task<JsonElement?> GetAsync(string ns, string name, CancellationToken ct)
        {
            lock (_gate)
            {
                if (Failure is not null) throw Failure;
                return Task.FromResult(Resources.TryGetValue($"{ns}/{name}", out var resource)
                    ? (JsonElement?)JsonSerializer.SerializeToElement(resource) : null);
            }
        }
        public Task<JsonElement> CreateAsync(string ns, JsonElement value, CancellationToken ct)
        {
            lock (_gate)
            {
                if (Failure is not null) throw Failure;
                var resource = JsonNode.Parse(value.GetRawText())!.AsObject();
                var key = $"{ns}/{resource["metadata"]!["name"]!.GetValue<string>()}";
                if (Resources.ContainsKey(key)) throw new UserProfileConflictException("Create race");
                resource["metadata"]!["resourceVersion"] = "1";
                Resources.Add(key, resource);
                return Task.FromResult(JsonSerializer.SerializeToElement(resource));
            }
        }
        public Task<JsonElement> ReplaceAsync(string ns, string name, JsonElement value, CancellationToken ct)
        {
            lock (_gate)
            {
                if (Failure is not null) throw Failure;
                var resource = JsonNode.Parse(value.GetRawText())!.AsObject();
                var current = Resources[$"{ns}/{name}"];
                if (current["metadata"]!["resourceVersion"]!.GetValue<string>() !=
                    resource["metadata"]!["resourceVersion"]!.GetValue<string>())
                    throw new UserProfileConflictException("Update race");
                resource["metadata"]!["resourceVersion"] = (int.Parse(current["metadata"]!["resourceVersion"]!.GetValue<string>()) + 1).ToString();
                Resources[$"{ns}/{name}"] = resource;
                return Task.FromResult(JsonSerializer.SerializeToElement(resource));
            }
        }
    }
}
