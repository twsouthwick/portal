using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using DigitalFortress.Kubernetes;
using DigitalFortress.Web;
using DigitalFortress.Web.Components;
using DigitalFortress.Web.Services;

var builder = WebApplication.CreateBuilder(args);
ComponentRoots.PreserveRoutedComponents();

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();

// Add services to the container.
AddInteractiveRazorComponents(builder.Services, builder.Environment.IsDevelopment());

builder.Services.AddFluentUIComponents();

var oidc = builder.Configuration.GetRequiredSection("Oidc");
var authority = oidc["Authority"] ?? throw new InvalidOperationException("Oidc:Authority is required.");
var clientId = oidc["ClientId"] ?? throw new InvalidOperationException("Oidc:ClientId is required.");
var clientSecret = oidc["ClientSecret"] ?? throw new InvalidOperationException("Oidc:ClientSecret is required.");
var apiAudience = oidc["ApiAudience"] ?? "digital-fortress-api";

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.Cookie.Name = "digital-fortress.session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    })
    .AddOpenIdConnect(options =>
    {
        options.Authority = authority;
        options.ClientId = clientId;
        options.ClientSecret = clientSecret;
        options.RequireHttpsMetadata = oidc.GetValue("RequireHttpsMetadata", true);
        options.ResponseType = "code";
        options.UsePkce = true;
        options.MapInboundClaims = false;
        // @spec AUTH-029 Profile operations key cookie principals by the validated ID-token issuer.
        options.ClaimActions.Remove("iss");
        options.SaveTokens = false;
        options.Scope.Add("groups");
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = "name",
            RoleClaimType = "groups"
        };
    });
// @spec AUTH-009
builder.Services
    .AddAuthentication()
    .AddJwtBearer(ClientManifestEndpointExtensions.AuthenticationScheme, options =>
    {
        options.Authority = authority;
        options.Audience = apiAudience;
        options.RequireHttpsMetadata = oidc.GetValue("RequireHttpsMetadata", true);
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            NameClaimType = "name",
            RoleClaimType = "groups"
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                if (context.Response.HasStarted)
                {
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/problem+json";
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                // @spec DELIVERY-036
                var body = JsonSerializer.Serialize(
                    new ProblemDetails
                    {
                        Type = "about:blank",
                        Title = "Unauthorized",
                        Status = StatusCodes.Status401Unauthorized
                    },
                    WebJsonContext.Default.ProblemDetails);
                await context.Response.WriteAsync(body, context.HttpContext.RequestAborted);
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        ClientManifestEndpointExtensions.AuthorizationPolicy,
        policy => policy
            .AddAuthenticationSchemes(ClientManifestEndpointExtensions.AuthenticationScheme)
            .RequireAuthenticatedUser());
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});
builder.Services.AddCascadingAuthenticationState();

// @spec DELIVERY-036
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, WebJsonContext.Default));

builder.Services.AddOutputCache();
// @spec AUTH-017 AUTH-018 SITE-019
builder.Services.AddOpenApi(options =>
{
    options.ShouldInclude = description => description.RelativePath is "api/manifest" or "api/manifest/changes" ||
        description.RelativePath?.StartsWith("api/profile", StringComparison.Ordinal) == true;
    // @spec AUTH-036
    options.AddOperationTransformer((operation, context, _) =>
    {
        if (context.Description.RelativePath?.StartsWith("api/profile", StringComparison.Ordinal) == true)
        {
            if (context.Description.RelativePath == "api/profile/changes")
                return Task.CompletedTask;
            operation.RequestBody?.Content?.Remove("*/*");
            if (context.Description.HttpMethod != "GET")
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match",
                    In = ParameterLocation.Header,
                    Required = true,
                    Description = "One specific strong profile ETag. Wildcard, weak and multiple validators are rejected.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                });
            }
            foreach (var (status, response) in operation.Responses ?? [])
            {
                if (!status.StartsWith('2') || response is not OpenApiResponse concrete) continue;
                concrete.Headers ??= new Dictionary<string, IOpenApiHeader>();
                concrete.Headers["ETag"] = new OpenApiHeader
                {
                    Description = "Strong account-scoped profile concurrency validator.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
            }
        }
        return Task.CompletedTask;
    });
    options.AddDocumentTransformer((document, _, _) =>
    {
        var components = document.Components ??= new OpenApiComponents();
        components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        components.SecuritySchemes.Add("Bearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = $"Access token for the configured API audience ({apiAudience})."
        });

        var requirement = new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", document)] = []
        };
        if (document.Paths is { } paths)
        {
            foreach (var path in paths.Values)
            {
                if (path.Operations is not { } operations)
                {
                    continue;
                }

                foreach (var operation in operations.Values)
                {
                    operation.Security ??= [];
                    operation.Security.Add(requirement);
                }
            }
        }

        return Task.CompletedTask;
    });
});

builder.Services.AddSingleton<IMarkdownConverter, MarkdownConverter>();
builder.Services.AddSingleton(DigitalFortressVersion.FromAssembly(typeof(Program).Assembly));

// Add client browser session service (JavaScript interop abstraction)
builder.Services.AddClientBrowserSession();

// @spec RUNTIME-006 RUNTIME-007
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Swick.DigitalFortress.Web");
var dataProtectionSecretName = builder.Configuration["DataProtection:KeyRing:SecretName"];
if (string.IsNullOrWhiteSpace(dataProtectionSecretName))
{
    dataProtection.PersistKeysToFileSystem(
        new DirectoryInfo(Path.Combine(Path.GetTempPath(), "swick.digital-fortress.web", "keys")));
}
else
{
    var dataProtectionNamespace = builder.Configuration["DataProtection:KeyRing:Namespace"];
    if (string.IsNullOrWhiteSpace(dataProtectionNamespace))
    {
        throw new InvalidOperationException(
            "DataProtection:KeyRing:Namespace is required when a Data Protection Secret is configured.");
    }

    dataProtection.PersistKeysToKubernetesSecret(dataProtectionNamespace, dataProtectionSecretName);
}

builder.AddDigitalFortressProvider(digitalFortress => digitalFortress.AddFile().AddKubernetes());
// @spec K8S-025 K8S-029
builder.Services.AddKubernetesUserProfiles(builder.Configuration);
builder.Services.AddScoped<UserProfileService>();
builder.Services.AddScoped<BrowserOfflinePreference>();
builder.Services.AddScoped<BrowserProfileSnapshots>();
builder.Services.AddScoped<BrowserProfileObserver>();
builder.Services.AddScoped<BrowserPersonalSites>();
// @spec UX-036 UX-037 SITE-049
builder.Services.AddScoped<UserSiteUsageService>();
builder.Services.AddScoped<BrowserSiteUsage>();

var app = builder.Build();

// @spec RUNTIME-010
var securityHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["X-Content-Type-Options"] =
        app.Configuration["SecurityHeaders:XContentTypeOptions"] ?? "nosniff",
    ["Referrer-Policy"] =
        app.Configuration["SecurityHeaders:ReferrerPolicy"] ?? "strict-origin-when-cross-origin",
    ["X-Frame-Options"] =
        app.Configuration["SecurityHeaders:XFrameOptions"] ?? "DENY"
};
var contentSecurityPolicy = app.Configuration["SecurityHeaders:ContentSecurityPolicy"];
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        foreach (var header in securityHeaders)
        {
            context.Response.Headers[header.Key] = header.Value;
        }

        if (string.IsNullOrWhiteSpace(contentSecurityPolicy))
        {
            context.Response.Headers.Remove("Content-Security-Policy");
        }
        else
        {
            context.Response.Headers["Content-Security-Policy"] = contentSecurityPolicy;
        }

        return Task.CompletedTask;
    });

    await next();
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseForwardedHeaders();
app.UseHttpsRedirection();
app.UseDigitalFortressVersionHeader();
app.UseUserProfilePrivacy();
app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

app.UseOutputCache();

app.MapStaticAssets()
    .AllowAnonymous();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    await antiforgery.ValidateRequestAsync(context);
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/auth/signed-out");
})
    .RequireAuthorization();

app.MapSiteContentEndpoints();
// @spec AUTH-008 AUTH-009 AUTH-010 AUTH-011 AUTH-012 AUTH-013 AUTH-014 AUTH-015 AUTH-016 SITE-017
app.MapClientManifestEndpoint();
// @spec AUTH-024 AUTH-025 AUTH-026 AUTH-027 AUTH-028
app.MapClientManifestChangesEndpoint();
app.MapNativeOidcMetadataEndpoint(app.Configuration);
app.MapUserProfileEndpoints();

app.MapDefaultEndpoints();

if (app.Environment.IsDevelopment())
{
    // @spec AUTH-017 AUTH-018 SITE-019
    app.MapOpenApi().RequireAuthorization();
}

app.Run();

// @spec DELIVERY-036
[UnconditionalSuppressMessage(
    "Trimming",
    "IL2026",
    Justification = "Routed components have explicit DynamicDependency roots, and circuit JSON payloads use the registered source-generated resolvers.")]
static void AddInteractiveRazorComponents(IServiceCollection services, bool detailedErrors)
{
    services.AddRazorComponents()
        .AddInteractiveServerComponents(options =>
        {
            options.DetailedErrors = detailedErrors;
#pragma warning disable ASPNETCORE9004, FLUENTUI0001 // Evaluation APIs that supply source-generated circuit JSON metadata for Native AOT.
            options.JsonTypeInfoResolvers.Add(WebJsonContext.Default);
            options.JsonTypeInfoResolvers.Add(FluentUIJsonSerializerContext.Default);
#pragma warning restore ASPNETCORE9004, FLUENTUI0001
        });
}

public partial class Program;
