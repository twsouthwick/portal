using System.ComponentModel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace DigitalFortress.Web.Services;

public static class UserProfileEndpointExtensions
{
    internal const int MaxRequestBytes = 256 * 1024;

    // @spec AUTH-030 AUTH-031 AUTH-035
    public static IApplicationBuilder UseUserProfilePrivacy(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/profile"))
            {
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers.Vary = "Authorization, Cookie";
            }
            return next(context);
        });

    // @spec AUTH-029 AUTH-030 AUTH-031 AUTH-032 AUTH-033 AUTH-034 AUTH-035 AUTH-036
    public static void MapUserProfileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/profile")
            .RequireAuthorization(ClientManifestEndpointExtensions.AuthorizationPolicy);
        Describe(group.MapGet("", (HttpContext context, UserProfileService service, ILoggerFactory logger) =>
            ExecuteAsync(context, service, logger, Operation.Get)), "GetUserProfile", "Read the account-private profile.")
            .Produces<UserProfileDocument>();
        group.MapGet("/changes", StreamChangesAsync)
            .WithName("GetUserProfileChanges")
            .WithSummary("Stream account-private profile invalidations.")
            .WithDescription("Generic changed or unavailable server-sent events. Subscribe before reading the profile; re-fetch after connection and each invalidation. The stream closes at bearer-token expiry.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden, "application/problem+json")
            .Produces<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json");
        Describe(group.MapPatch("", (HttpContext context, UserProfileService service, ILoggerFactory logger) =>
            ExecuteAsync(context, service, logger, Operation.Patch)), "PatchUserProfile", "Atomically apply JSON Merge Patch.")
            // Keep unsupported media on this bearer-authorized handler, not routing's unauthenticated 415 endpoint.
            .Accepts<JsonElement>("application/merge-patch+json", "*/*")
            .Produces<UserProfileDocument>();
        Describe(group.MapPost("/sites", (HttpContext context, UserProfileService service, ILoggerFactory logger) =>
            ExecuteAsync(context, service, logger, Operation.CreateSite)), "CreateUserProfileSite", "Create a personal site with a server-issued UUID.")
            .Accepts<UserProfileSiteInput>("application/json", "*/*")
            .Produces<UserProfileCreatedSite>(201);
        Describe(group.MapPost("/migrations/hide-offline-apps", (HttpContext context, UserProfileService service, ILoggerFactory logger) =>
            ExecuteAsync(context, service, logger, Operation.Migrate)), "MigrateUserProfileHideOfflineApps", "Import or safely skip a legacy preference.")
            .Accepts<UserProfileMigrationInput>("application/json", "*/*")
            .Produces<UserProfileMigrationResponse>();
        Describe(group.MapDelete("", (HttpContext context, UserProfileService service, ILoggerFactory logger) =>
            ExecuteAsync(context, service, logger, Operation.Reset)), "ResetUserProfile", "Reset editable data while retaining migration protection.")
            .Produces(204);
    }

    // @spec AUTH-038 AUTH-039 AUTH-041
    private static async Task<IResult> StreamChangesAsync(
        HttpContext context, UserProfileService service, IHostApplicationLifetime lifetime, ILoggerFactory loggerFactory)
    {
        var expiry = GetTokenExpiry(context);
        var remaining = expiry is { } expires ? expires - DateTimeOffset.UtcNow : TimeSpan.Zero;
        if (remaining <= TimeSpan.Zero)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");
        }

        UserProfileChangeSubscription subscription;
        try
        {
            subscription = service.Subscribe(context.User);
        }
        catch (UserProfileRequestException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
        catch (Exception exception) when (exception is UserProfileUnavailableException or UserProfileDataException)
        {
            loggerFactory.CreateLogger(nameof(UserProfileEndpointExtensions))
                .LogError(exception, "Profile change monitoring is unavailable.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "User profile change monitoring is temporarily unavailable.");
        }

        using (subscription)
        using (var stream = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping))
        {
            var maximumDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);
            stream.CancelAfter(remaining > maximumDelay ? maximumDelay : remaining);
            var cancellationToken = stream.Token;
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            var heartbeat = context.RequestServices.GetService<IOptions<UserProfileChangeStreamOptions>>()?.Value.HeartbeatInterval
                ?? TimeSpan.FromSeconds(15);
            try
            {
                using var timer = new PeriodicTimer(heartbeat);
                var changed = subscription.ReadAsync(cancellationToken).AsTask();
                var heartbeatElapsed = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (await Task.WhenAny(changed, heartbeatElapsed) == changed)
                    {
                        var state = await changed == UserProfileChange.Changed ? "changed" : "unavailable";
                        await context.Response.WriteAsync($"event: {state}\ndata: {state}\n\n", cancellationToken);
                        await context.Response.Body.FlushAsync(cancellationToken);
                        changed = subscription.ReadAsync(cancellationToken).AsTask();
                    }
                    else
                    {
                        if (!await heartbeatElapsed) break;
                        await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                        await context.Response.Body.FlushAsync(cancellationToken);
                        heartbeatElapsed = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
        return Results.Empty;
    }

    private static DateTimeOffset? GetTokenExpiry(HttpContext context)
    {
        var expires = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        if (long.TryParse(context.User.FindFirst("exp")?.Value, out var seconds) &&
            seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() &&
            seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var claimExpiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return expires is { } ticketExpiry && ticketExpiry < claimExpiry ? ticketExpiry : claimExpiry;
        }
        return expires;
    }

    private static RouteHandlerBuilder Describe(RouteHandlerBuilder endpoint, string name, string summary)
    {
        endpoint.WithName(name).WithSummary(summary).WithDescription(
            name == "GetUserProfile"
                ? "Returns sparse settings, personal sites and server-owned instance scope. ETag is a strong concurrency validator; responses are private, no-store."
                : "Requires one specific strong If-Match ETag; missing returns 428, stale returns 412, weak/wildcard/multiple tags return 400. Success includes ETag. Identical migration retries replay before stale comparison; different-body ID reuse returns 409.");
        var statuses = name switch
        {
            "GetUserProfile" => new[] { 401, 403, 503 },
            "ResetUserProfile" => [400, 401, 403, 412, 428, 503],
            "PatchUserProfile" => [400, 401, 403, 404, 412, 413, 415, 428, 503],
            "MigrateUserProfileHideOfflineApps" => [400, 401, 403, 409, 412, 413, 415, 428, 503],
            _ => [400, 401, 403, 412, 413, 415, 428, 503]
        };
        foreach (var status in statuses)
            endpoint.Produces<ProblemDetails>(status, "application/problem+json");
        return endpoint;
    }

    private static async Task<IResult> ExecuteAsync(
        HttpContext context, UserProfileService service, ILoggerFactory loggerFactory, Operation operation)
    {
        var cancellationToken = context.RequestAborted;
        var tag = context.Request.Headers.IfMatch.ToString();
        try
        {
            if (operation != Operation.Get) UserProfileService.RequirePrecondition(tag);
            UserProfileSnapshot snapshot;
            JsonElement? body = null;
            var status = 200;
            switch (operation)
            {
                case Operation.Get:
                    snapshot = await service.GetAsync(context.User, cancellationToken);
                    body = snapshot.Profile;
                    break;
                case Operation.Patch:
                    snapshot = await service.PatchAsync(context.User, tag,
                        await ReadBodyAsync(context.Request, "application/merge-patch+json", cancellationToken), cancellationToken);
                    body = snapshot.Profile;
                    break;
                case Operation.CreateSite:
                    var created = await service.CreateSiteAsync(context.User, tag,
                        await ReadBodyAsync(context.Request, "application/json", cancellationToken), cancellationToken);
                    snapshot = created.Snapshot;
                    body = created.Site;
                    status = 201;
                    break;
                case Operation.Migrate:
                    var migrated = await service.MigrateHideOfflineAppsAsync(context.User, tag,
                        await ReadBodyAsync(context.Request, "application/json", cancellationToken), cancellationToken);
                    snapshot = migrated.Snapshot;
                    body = UserProfileService.ToElement(new JsonObject
                    {
                        ["outcome"] = migrated.Outcome,
                        ["profile"] = JsonNode.Parse(snapshot.Profile.GetRawText())
                    });
                    break;
                case Operation.Reset:
                    snapshot = await service.ResetAsync(context.User, tag, cancellationToken);
                    status = 204;
                    break;
                default:
                    throw new InvalidOperationException("Unknown profile operation.");
            }
            context.Response.Headers.ETag = snapshot.ETag;
            return body is { } value ? Results.Json(value, WebJsonContext.Default.JsonElement, statusCode: status) : Results.StatusCode(status);
        }
        catch (UserProfileRequestException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
        catch (Exception exception) when (exception is UserProfileUnavailableException or UserProfileDataException)
        {
            loggerFactory.CreateLogger(nameof(UserProfileEndpointExtensions))
                .LogError(exception, "The user profile operation failed.");
            return Results.Problem(statusCode: 503, title: "User profile storage is temporarily unavailable.");
        }
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpRequest request, string expectedMedia, CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType.ToString(), expectedMedia, StringComparison.OrdinalIgnoreCase) ||
            media.Charset.HasValue && !string.Equals(HeaderUtilities.RemoveQuotes(media.Charset).ToString(), "utf-8", StringComparison.OrdinalIgnoreCase))
            throw new UserProfileRequestException(415, $"Use {expectedMedia} with UTF-8 JSON.");
        if (request.ContentLength > MaxRequestBytes)
            throw new UserProfileRequestException(413, "The profile request exceeds 256 KiB.");
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > MaxRequestBytes)
                throw new UserProfileRequestException(413, "The profile request exceeds 256 KiB.");
            buffer.Write(chunk, 0, read);
        }
        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new UserProfileRequestException(400, "The request must contain valid JSON.");
        }
    }

    private enum Operation { Get, Patch, CreateSite, Migrate, Reset }
}

[Description("Version 1 account-private profile. An absent hideOfflineApps setting has the UI default false.")]
public sealed record UserProfileDocument(int SchemaVersion, string InstanceId,
    Dictionary<string, bool> Settings, Dictionary<string, UserProfileSiteInput> Sites);

public sealed record UserProfileSiteInput(string Name, string Url, string? Description, string? Icon, string[]? Categories);
public sealed record UserProfileCreatedSite(string Id, string Name, string Url, string? Description, string? Icon, string[]? Categories);
public sealed record UserProfileMigrationInput(Guid IdempotencyId, bool HideOfflineApps);
public sealed record UserProfileMigrationResponse(string Outcome, UserProfileDocument Profile);

public sealed class UserProfileChangeStreamOptions
{
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);
}
