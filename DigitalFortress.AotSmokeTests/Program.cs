using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using DigitalFortress.Kubernetes;
using k8s;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

await VerifyWatchesAsync();
VerifyAntiforgeryPersistence();

// @spec SITE-031 SITE-033 SITE-046
static async Task VerifyWatchesAsync()
{
    WatchEventType[] expected = [WatchEventType.Added, WatchEventType.Modified, WatchEventType.Deleted, WatchEventType.Bookmark];
    const string events = """
        {"type":"ADDED","object":{"metadata":{"name":"test","resourceVersion":"2"},"extra":{"retained":true}}}
        {"type":"MODIFIED","object":{"metadata":{"name":"test","resourceVersion":"3"},"extra":{"retained":true}}}
        {"type":"DELETED","object":{"metadata":{"name":"test","resourceVersion":"4"},"extra":{"retained":true}}}
        {"type":"BOOKMARK","object":{"metadata":{"resourceVersion":"5"}}}
        """;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    foreach (var kind in Enum.GetValues<KubernetesResourceKind>())
    {
        using var kubernetes = CreateClient(new WatchHandler(events + "\n"));
        var client = new KubernetesResourceClient(kubernetes);
        var connected = false;
        var count = 0;
        await foreach (var change in client.WatchAsync(new(kind, "test", "app=test"), "1", 30,
            timeout.Token, () => connected = true))
        {
            Require(count < expected.Length && change.Type == expected[count], $"{kind}: unexpected watch event.");
            Require(change.Object.GetProperty("metadata").GetProperty("resourceVersion").GetString() == (count + 2).ToString(),
                $"{kind}: resource version was lost.");
            if (change.Type != WatchEventType.Bookmark)
                Require(change.Object.GetProperty("extra").GetProperty("retained").GetBoolean(), $"{kind}: raw payload was lost.");
            count++;
        }
        Require(connected && count == expected.Length, $"{kind}: watch did not deliver all events.");
        Console.WriteLine($"{kind}: raw events and bookmark passed.");
    }

    using var expired = CreateClient(new WatchHandler("""
        {"type":"ERROR","object":{"kind":"Status","apiVersion":"v1","code":410,"reason":"Expired","message":"too old resource version"}}
        """ + "\n"));
    try
    {
        await foreach (var _ in new KubernetesResourceClient(expired).WatchAsync(KubernetesResourceKey.Sites, "1", 30, timeout.Token)) { }
        throw new InvalidOperationException("Status watch error was not reported.");
    }
    catch (KubernetesWatchException exception) when (exception.Message.Contains("too old resource version", StringComparison.Ordinal))
    {
        Console.WriteLine("Status watch error decoding passed.");
    }
}

// @spec AUTH-006 DELIVERY-036
[UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "AntiforgeryRoots preserves the framework service's persistent properties; this test exercises that reflection boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "AntiforgeryRoots preserves the token's JSON metadata; this test exercises the framework's reflection serialization path.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The persisted token is a statically preserved non-generic type; the test intentionally uses the framework's reflection serialization path.")]
static void VerifyAntiforgeryPersistence()
{
    AntiforgeryRoots.Preserve();
    var builder = WebApplication.CreateBuilder();
    builder.Services.AddRazorComponents();
    using var services = builder.Services.BuildServiceProvider();
    using var scope = services.CreateScope();
    var antiforgery = scope.ServiceProvider.GetRequiredService<AntiforgeryStateProvider>();
    var property = antiforgery.GetType().GetProperty("CurrentToken")
        ?? throw new InvalidOperationException("Blazor's persistent antiforgery token property was trimmed.");
    var encoded = JsonSerializer.Serialize(new AntiforgeryRequestToken("request-token", "__RequestVerificationToken"));
    var decoded = JsonSerializer.Deserialize<AntiforgeryRequestToken>(encoded)
        ?? throw new InvalidOperationException("Antiforgery token was not deserialized.");
    property.SetValue(antiforgery, decoded);
    var token = antiforgery.GetAntiforgeryToken();
    Require(token?.Value == "request-token" && token.FormFieldName == "__RequestVerificationToken",
        "The interactive antiforgery token was not restored.");
    Console.WriteLine("Antiforgery token persistence passed.");
}

static k8s.Kubernetes CreateClient(DelegatingHandler handler) =>
    new(new KubernetesClientConfiguration { Host = "http://localhost" }, handler);

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class WatchHandler(string events) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(events)
        });
}
