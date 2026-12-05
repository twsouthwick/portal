using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace DigitalFortress.Web.Services;

public static class ClientManifestEndpointExtensions
{
    public const string AuthenticationScheme = "ClientManifestBearer";
    public const string AuthorizationPolicy = "ClientManifest";
    public const string ChangesPath = "/api/manifest/changes";

    /// <summary>
    /// Adds <c>Digital-Fortress-Version</c> to every manifest response, including authentication challenges.
    /// </summary>
    /// @spec AUTH-023
    public static IApplicationBuilder UseDigitalFortressVersionHeader(this IApplicationBuilder app)
    {
        var version = app.ApplicationServices.GetRequiredService<DigitalFortressVersion>().Value;
        return app.Use((context, next) =>
        {
            if (context.Request.Path.Equals("/api/manifest", StringComparison.OrdinalIgnoreCase) ||
                context.Request.Path.Equals(ChangesPath, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers[DigitalFortressVersion.HeaderName] = version;
                    return Task.CompletedTask;
                });
            }

            return next(context);
        });
    }

    public static void MapClientManifestEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/manifest", async (
            HttpContext context,
            IDigitalFortressProvider digitalFortress,
            IOptions<HttpJsonOptions> jsonOptions,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var logger = loggerFactory.CreateLogger(nameof(ClientManifestEndpointExtensions));
            DigitalFortressDetails details;
            try
            {
                details = await digitalFortress.GetSiteDetailsAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to create the client manifest.");
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The client manifest is temporarily unavailable.");
            }

            var manifest = ClientManifest.Create(details, context.User);
            // @spec DELIVERY-036
            var body = JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                (JsonTypeInfo<ClientManifest>)jsonOptions.Value.SerializerOptions.GetTypeInfo(typeof(ClientManifest)));
            var etag = new EntityTagHeaderValue(
                $"\"{Convert.ToHexString(SHA256.HashData(body))}\"");

            context.Response.Headers.CacheControl = "private, no-cache";
            context.Response.Headers.Vary = "Authorization, Cookie";
            context.Response.Headers.ETag = etag.ToString();

            var ifNoneMatch = context.Request.GetTypedHeaders().IfNoneMatch;
            if (ifNoneMatch?.Any(candidate =>
                candidate.Tag == "*" ||
                string.Equals(candidate.Tag.ToString(), etag.Tag.ToString(), StringComparison.Ordinal)) == true)
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.Bytes(body, "application/json");
        })
        .RequireAuthorization(AuthorizationPolicy)
        .WithName("GetClientManifest")
        .WithSummary("Get the current user's client manifest.")
        .WithDescription("Returns the role-filtered client manifest for the authenticated user.")
        .Produces<ClientManifest>()
        .Produces(StatusCodes.Status304NotModified)
        .Produces<ProblemDetails>(
            StatusCodes.Status401Unauthorized,
            contentType: "application/problem+json")
        .Produces<ProblemDetails>(
            StatusCodes.Status503ServiceUnavailable,
            contentType: "application/problem+json");
    }

    /// <summary>
    /// Streams generic catalog invalidations so native clients know when to re-fetch their manifest.
    /// </summary>
    /// @spec AUTH-024 AUTH-025 AUTH-026 AUTH-027 AUTH-028
    public static void MapClientManifestChangesEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ChangesPath, async (
            HttpContext context,
            IDigitalFortressProvider digitalFortress,
            IHostApplicationLifetime lifetime,
            IServiceProvider services,
            CancellationToken requestAborted) =>
        {
            var expires = GetTokenExpiry(context);
            var lifetimeRemaining = expires is { } expiry ? expiry - DateTimeOffset.UtcNow : TimeSpan.Zero;
            if (lifetimeRemaining <= TimeSpan.Zero)
            {
                return;
            }

            var heartbeat = services.GetService<IOptions<ManifestChangeStreamOptions>>()?.Value.HeartbeatInterval
                ?? new ManifestChangeStreamOptions().HeartbeatInterval;
            using var stream = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, lifetime.ApplicationStopping);
            stream.CancelAfter(lifetimeRemaining);
            var cancellationToken = stream.Token;

            var pending = Channel.CreateBounded<bool>(
                new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
            using var subscription = ChangeToken.OnChange(digitalFortress.GetChangeToken, () => pending.Writer.TryWrite(true));

            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(ClientManifestEndpointExtensions));
            try
            {
                await WriteStateAsync(context, digitalFortress, logger, cancellationToken);
                using var heartbeatTimer = new PeriodicTimer(heartbeat);
                var changed = pending.Reader.WaitToReadAsync(cancellationToken).AsTask();
                var heartbeatElapsed = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (await Task.WhenAny(changed, heartbeatElapsed) == changed)
                    {
                        if (!await changed)
                        {
                            break;
                        }
                        pending.Reader.TryRead(out _);
                        await WriteStateAsync(context, digitalFortress, logger, cancellationToken);
                        changed = pending.Reader.WaitToReadAsync(cancellationToken).AsTask();
                    }
                    else
                    {
                        if (!await heartbeatElapsed)
                        {
                            break;
                        }
                        await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                        await context.Response.Body.FlushAsync(cancellationToken);
                        heartbeatElapsed = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        })
        .RequireAuthorization(AuthorizationPolicy)
        .WithName("GetClientManifestChanges")
        .WithSummary("Stream client manifest change notifications.")
        .WithDescription(
            "Server-sent events stream. Each event is a generic `changed` or `unavailable` notification " +
            "describing the current catalog state; clients re-fetch `/api/manifest` after `changed`. " +
            "Comment lines are heartbeats. The stream closes when the bearer token expires.")
        .Produces(StatusCodes.Status200OK, contentType: "text/event-stream")
        .Produces<ProblemDetails>(
            StatusCodes.Status401Unauthorized,
            contentType: "application/problem+json");
    }

    private static async Task WriteStateAsync(
        HttpContext context, IDigitalFortressProvider digitalFortress, ILogger logger, CancellationToken cancellationToken)
    {
        string state;
        try
        {
            await digitalFortress.GetSiteDetailsAsync(cancellationToken);
            state = "changed";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The client manifest is unavailable for change notifications.");
            state = "unavailable";
        }

        await context.Response.WriteAsync($"event: {state}\ndata: {state}\n\n", cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);
    }

    private static DateTimeOffset? GetTokenExpiry(HttpContext context)
    {
        if (context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc is { } expires)
        {
            return expires;
        }

        return long.TryParse(context.User.FindFirst("exp")?.Value, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }
}

public sealed class ManifestChangeStreamOptions
{
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);
}
