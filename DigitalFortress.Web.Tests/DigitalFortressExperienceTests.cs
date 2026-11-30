using System.Text.RegularExpressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.Extensions.Primitives;
using Microsoft.JSInterop;
using DigitalFortress.Web.Browser;
using DigitalFortress.Web.Components;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class DigitalFortressExperienceTests
{
    // @spec UX-013 UX-015
    [Fact]
    public async Task Categories_SelectBackAndFilterPreserveNavigation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new CategoryRenderer(provider);
        var photos = new SiteInfo { Id = "photos", Name = "Photos app", Categories = ["Media", "Family"] };
        var films = new SiteInfo { Id = "films", Name = "Films app", Categories = ["Media"] };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.Show([photos, films]);
            await renderer.Click("Family");
            Assert.Contains("Photos app", renderer.Text());
            Assert.DoesNotContain("Films app", renderer.Text());
            await renderer.Click(null);
            Assert.DoesNotContain("Photos app", renderer.Text());
            await renderer.Click("Media");
            Assert.Contains("Films app", renderer.Text());
            await renderer.Show([films]);
            Assert.Contains("Films app", renderer.Text());
            Assert.DoesNotContain("Photos app", renderer.Text());
            await renderer.Show([photos with { Categories = ["Family"] }]);
            Assert.DoesNotContain("Photos app", renderer.Text());
            Assert.Contains("Family", renderer.Text());
        });
    }

    // @spec UX-013
    [Fact]
    public async Task Categories_InitiallyRenderOnlyCategoriesWithCounts()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<SiteCategoryView>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteCategoryView.Sites)] = new[]
                    {
                        new SiteInfo { Id = "photos", Name = "Photos app", Categories = ["Media", "Family"] },
                        new SiteInfo { Id = "films", Name = "Films app", Categories = ["Media"] },
                        new SiteInfo { Id = "wiki", Name = "Wiki app" }
                    }
                }));
            return result.ToHtmlString();
        });
        Assert.DoesNotContain("Photos app", html);
        Assert.DoesNotContain("Films app", html);
        Assert.DoesNotContain("subsite-card", html);
        Assert.Contains("data-category=\"Family\"", html);
        Assert.Contains("data-category=\"Media\"", html);
        Assert.Contains("data-category=\"Other\"", html);
        Assert.Contains("2 sites", html);
        Assert.True(html.IndexOf("data-category=\"Family\"", StringComparison.Ordinal)
            < html.IndexOf("data-category=\"Media\"", StringComparison.Ordinal));
    }

    // @spec UX-009 UX-011
    [Fact]
    public async Task Grid_RendersFillHeightCardsAndSemanticHeadings()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<SiteGrid>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteGrid.Category)] = "Tools",
                    [nameof(SiteGrid.Sites)] = new[]
                    {
                        new SiteInfo { Id = "short", Name = "Short", Description = "Short description" },
                        new SiteInfo { Id = "long", Name = "Long", Description = new string('x', 500) }
                    }
                }));
            return result.ToHtmlString();
        });

        var cards = Regex.Matches(html, "<div[^>]*class=\"fluent-card subsite-card\"[^>]*>");
        Assert.Equal(2, cards.Count);
        foreach (Match card in cards)
        {
            Assert.Matches("height:\\s*100%", card.Value);
        }

        Assert.Contains("<h2>Tools</h2>", html);
        Assert.Contains("<h3>Short</h3>", html);
        Assert.Contains("<h3>Long</h3>", html);
        Assert.DoesNotContain("typo=\"Typography.", html);
    }

    // @spec UX-012
    [Theory]
    [InlineData("1.4.1-alpha.0.3+0123456789abcdef", "1.4.1-alpha.0.3")]
    [InlineData("2.0.0", "2.0.0")]
    public void DigitalFortressVersion_RemovesBuildMetadata(string informationalVersion, string expected)
    {
        Assert.Equal(expected, new DigitalFortressVersion(informationalVersion).Value);
    }

    // @spec UX-012
    [Fact]
    public async Task SignedOutLayout_RendersVersionFooter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new DigitalFortressVersion("1.4.1-alpha.0.3+abc"));
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<DigitalFortress.Web.Components.Layout.SignedOutLayout>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(LayoutComponentBase.Body)] = (RenderFragment)(builder => builder.AddContent(0, "Signed out"))
                }));
            return result.ToHtmlString();
        });

        Assert.Matches("<footer[^>]*class=\"version-footer\"[^>]*>Version 1\\.4\\.1-alpha\\.0\\.3</footer>", html);
    }

    // @spec UX-014 UX-015 UX-016
    [Fact]
    public async Task SiteProvider_UpdatesLiveAndShowsUnavailableState()
    {
        var digitalFortress = new LiveProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<IDigitalFortressProvider>(digitalFortress);
        services.AddSingleton<IClientBrowserSession, TestBrowserSession>();
        services.AddSingleton<AuthenticationStateProvider, AnonymousAuthenticationStateProvider>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new SiteProviderRenderer(provider);

        await renderer.Dispatcher.InvokeAsync(renderer.Show);
        await renderer.WaitFor(() => renderer.State() is null && renderer.Text().Contains("Photos"));

        digitalFortress.Update(new SiteInfo { Id = "films", Name = "Films" });
        await renderer.WaitFor(() => renderer.Text().Contains("Films") && !renderer.Text().Contains("Photos"));

        digitalFortress.Fail();
        await renderer.WaitFor(() => renderer.State() == "unavailable");
        Assert.DoesNotContain("Films", renderer.Text());

        digitalFortress.Update(new SiteInfo { Id = "admin", Name = "Admin", Roles = ["admin"] }, new SiteInfo { Id = "photos", Name = "Photos" });
        await renderer.WaitFor(() => renderer.State() is null && renderer.Text().Contains("Photos"));
        Assert.DoesNotContain("Admin", renderer.Text());
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://digital-fortress.test/", "https://digital-fortress.test/");

        protected override void NavigateToCore(string uri, bool forceLoad) => throw new NotSupportedException();
    }

    private sealed class NoJavaScriptRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "Blazor._internal.domWrapper.focus")
                return ValueTask.FromResult(default(TValue)!);
            throw new NotSupportedException("Rendering must not invoke other JavaScript.");
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new NotSupportedException("Static rendering must not invoke JavaScript.");
    }

#pragma warning disable BL0006 // Exercise actual component events without introducing another test framework.
    private sealed class CategoryRenderer : Renderer
    {
        public CategoryRenderer(IServiceProvider services)
            : base(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>())
        {
            ElementReferenceContext = new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>());
        }

        private int? rootId;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Component rendering failed.", exception);

        public Task Show(SiteInfo[] sites)
        {
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteCategoryView)));
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(SiteCategoryView.Sites)] = sites }));
        }

        private IEnumerable<RenderTreeFrame> Frames(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                yield return frame;
                if (frame.FrameType == RenderTreeFrameType.Component)
                    foreach (var child in Frames(frame.ComponentId))
                        yield return child;
            }
        }

        public string Text() => string.Join(" ", Frames(rootId!.Value)
            .Where(frame => frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
            .Select(frame => frame.FrameType == RenderTreeFrameType.Text ? frame.TextContent : frame.MarkupContent));

        public Task Click(string? category)
        {
            var frames = Frames(rootId!.Value).ToArray();
            for (var i = 0; i < frames.Length; i++)
            {
                if (frames[i].FrameType != RenderTreeFrameType.Element || frames[i].ElementName != "button")
                    continue;
                var attributes = frames.Skip(i + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray();
                var value = attributes.FirstOrDefault(frame => frame.AttributeName == "data-category").AttributeValue as string;
                if (value != category)
                    continue;
                var handler = attributes.Single(frame => frame.AttributeName == "onclick").AttributeEventHandlerId;
                return DispatchEventAsync(handler, null, new MouseEventArgs());
            }
            throw new InvalidOperationException($"Category button not found: {category ?? "Back"}");
        }
    }
#pragma warning restore BL0006

    private sealed class LiveProvider : IDigitalFortressProvider
    {
        private CancellationTokenSource _changes = new();
        private DigitalFortressDetails? _details = new("Live") { Sites = [new SiteInfo { Id = "photos", Name = "Photos" }] };

        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            Volatile.Read(ref _details) is { } details
                ? ValueTask.FromResult(details)
                : ValueTask.FromException<DigitalFortressDetails>(new DigitalFortressCatalogUnavailableException("down"));

        public IChangeToken GetChangeToken() => new CancellationChangeToken(Volatile.Read(ref _changes).Token);

        public void Update(params SiteInfo[] sites) => Publish(new DigitalFortressDetails("Live") { Sites = sites });

        public void Fail() => Publish(null);

        private void Publish(DigitalFortressDetails? details)
        {
            Volatile.Write(ref _details, details);
            Interlocked.Exchange(ref _changes, new CancellationTokenSource()).Cancel();
        }
    }

    private sealed class TestBrowserSession : IClientBrowserSession
    {
        public Task OpenUrlInNewTabAsync(string url) => throw new NotSupportedException();
        public Task<bool> LaunchAppUrlAsync(string url) => throw new NotSupportedException();
        public Task<BrowserInfo> GetBrowserInfoAsync() => Task.FromResult(new BrowserInfo
        {
            Browser = "Test",
            BrowserVersion = "1",
            PlatformVersion = "1",
            Architecture = "x64",
            IsMobile = false,
            IsPrivate = false
        });
    }

    private sealed class AnonymousAuthenticationStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

#pragma warning disable BL0006
    private sealed class SiteProviderRenderer : Renderer
    {
        private int? rootId;

        public SiteProviderRenderer(IServiceProvider services)
            : base(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>())
        {
        }

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Component rendering failed.", exception);

        public Task Show()
        {
            rootId = AssignRootComponentId(InstantiateComponent(typeof(SiteProvider)));
            RenderFragment<DigitalFortressDetails> content = details => builder =>
                builder.AddContent(0, string.Join(",", details.Sites.Select(site => site.Name)));
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(SiteProvider.ChildContent)] = content }));
        }

        public async Task WaitFor(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!await Dispatcher.InvokeAsync(condition))
            {
                Assert.True(DateTime.UtcNow < deadline, "Component did not reach the expected state.");
                await Task.Delay(10);
            }
        }

        private IEnumerable<RenderTreeFrame> Frames(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                yield return frame;
                if (frame.FrameType == RenderTreeFrameType.Component)
                    foreach (var child in Frames(frame.ComponentId))
                        yield return child;
            }
        }

        public string Text() => string.Join(" ", Frames(rootId!.Value)
            .Where(frame => frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
            .Select(frame => frame.FrameType == RenderTreeFrameType.Text ? frame.TextContent : frame.MarkupContent));

        public string? State() => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "data-catalog-state")
            .Select(frame => frame.AttributeValue as string)
            .FirstOrDefault();
    }
#pragma warning restore BL0006
}
