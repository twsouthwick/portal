var builder = DistributedApplication.CreateBuilder(args);

// @spec RUNTIME-002
var clientSecret = builder.AddParameter("digital-fortress-client-secret", secret: true);
var authelia = builder.AddAuthelia("authelia");

builder.AddDotnetProject("media", "../DigitalFortress.Web/DigitalFortress.Web.csproj", options => options.LaunchProfileName = "media")
    .WithExternalHttpEndpoints()
    .AddDigitalFortressDefaults(clientSecret)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithHttpHealthCheck("/health")
    .WaitFor(authelia);

builder.AddDotnetProject("admin", "../DigitalFortress.Web/DigitalFortress.Web.csproj", options => options.LaunchProfileName = "admin")
    .WithExternalHttpEndpoints()
    .AddDigitalFortressDefaults(clientSecret)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithHttpHealthCheck("/health")
    .WaitFor(authelia);


builder.Build().Run();

static class DigitalFortressAppExtensions
{
    public static IResourceBuilder<T> AddDigitalFortressDefaults<T>(this IResourceBuilder<T> builder, IResourceBuilder<ParameterResource> clientSecret)
        where T : IResource, IResourceWithEndpoints, IResourceWithEnvironment
    {
        return builder
            .WithEnvironment("Oidc__Authority", AutheliaResource.Issuer)
            .WithEnvironment("Oidc__ClientId", "digital-fortress-web")
            .WithEnvironment("Oidc__NativeClientId", "digital-fortress-native")
            .WithEnvironment("Oidc__NativeScopes", "openid groups offline_access")
            .WithEnvironment("Oidc__ClientSecret", clientSecret);
    }
}