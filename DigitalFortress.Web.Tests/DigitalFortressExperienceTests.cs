using System.Text.RegularExpressions;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.Extensions.Primitives;
using Microsoft.JSInterop;
using DigitalFortress.Web.Browser;
using DigitalFortress.Web.Components;
using DigitalFortress.Web.Components.Pages;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class CircuitJsonTests(DigitalFortressWebApplicationFactory factory)
    : IClassFixture<DigitalFortressWebApplicationFactory>
{
    // @spec DELIVERY-036
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyboardArrays_UseCircuitMetadataWithoutReflection(bool empty)
    {
        var circuit = factory.Services.GetRequiredService<IOptions<CircuitOptions>>().Value;
#pragma warning disable ASPNETCORE9004 // Exercise the production Native AOT circuit resolver registration.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(circuit.JsonTypeInfoResolvers.ToArray())
        };
#pragma warning restore ASPNETCORE9004
        KeyCode[] keys = empty ? [] : [KeyCode.Enter, KeyCode.Escape];

        var json = JsonSerializer.Serialize<object>(keys, options);

        Assert.Equal(empty ? "[]" : $"[{(int)KeyCode.Enter},{(int)KeyCode.Escape}]", json);
        Assert.Equal(keys, JsonSerializer.Deserialize<KeyCode[]>(json, options));
    }
}

public sealed class DigitalFortressExperienceTests
{
    // @spec UX-015
    [Fact]
    public async Task OfflineCard_ShowsStatusAndDisabledLaunchesButKeepsGuide()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<SiteCard>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteCard.Site)] = new SiteInfo
                    {
                        Id = "offline", Name = "Offline app", IsAvailable = false,
                        Url = "https://offline.example", UsageInstructions = "Guide",
                        Apps = [new SiteApp { Name = "Player", Scheme = "player://", StoreId = "id" }]
                    }
                }));
            return result.ToHtmlString();
        });
        Assert.Contains("data-available=\"false\"", html);
        Assert.Contains(">Offline<", html);
        Assert.True(Regex.Matches(html, "<(?:button|fluent-button)[^>]*disabled").Count == 2, html);
        Assert.Equal(3, Regex.Matches(html, "<(?:button|fluent-button)\\s").Count);
        Assert.DoesNotContain("cursor: pointer", html);
    }

    // @spec UX-015
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task UsageModal_DisablesOfflineLaunchesButKeepsGuide(bool isAvailable, int disabledLaunches)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(new LiveProvider());
        services.AddSingleton<BrowserProfileSnapshots>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<RenderableUsageModal>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(UsageModal.Content)] = new SiteInfo
                    {
                        Id = "app", Name = "App", IsAvailable = isAvailable,
                        Url = "https://app.example", UsageInstructions = "Guide content",
                        Apps = [new SiteApp { Name = "Player", Scheme = "player://", StoreId = "id" }]
                    }
                }));
            return result.ToHtmlString();
        });

        Assert.Contains("Guide content", html);
        Assert.Contains("Open Web", html);
        Assert.Contains("Open Player", html);
        Assert.Equal(2, Regex.Matches(html, "<(?:button|fluent-button)\\s").Count);
        Assert.Equal(disabledLaunches, Regex.Matches(html, "<(?:button|fluent-button)[^>]*disabled").Count);
    }

    // @spec UX-021
    [Fact]
    public async Task UsageModal_ClosesAndHidesContentWhenCatalogChanges()
    {
        var liveProvider = new LiveProvider();
        RenderableUsageModal.ResetClosed();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(liveProvider);
        services.AddSingleton<BrowserProfileSnapshots>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<RenderableUsageModal>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(UsageModal.Content)] = new SiteInfo
                {
                    Id = "app", Name = "App", UsageInstructions = "Stale guide",
                    Apps = [new SiteApp { Name = "Player", Scheme = "player://", StoreId = "id" }]
                }
            })));
        var initialHtml = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("Stale guide", initialHtml);

        liveProvider.Update(new SiteInfo { Id = "app", Name = "Updated app" });
        await Task.Delay(20);

        var updatedHtml = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.DoesNotContain("Stale guide", updatedHtml);
        Assert.DoesNotContain("Open Player", updatedHtml);
        Assert.True(RenderableUsageModal.Closed);
    }

    // @spec UX-021 UX-034
    [Fact]
    public async Task UsageModal_ClosesWhenTheAccountProfileChanges()
    {
        var snapshots = new BrowserProfileSnapshots();
        var user = BrowserOfflinePreferenceTests.Alice;
        var profile = System.Text.Json.JsonSerializer.SerializeToElement(new { instanceId = "instance-a" });
        snapshots.Publish(new object(), user, new UserProfileSnapshot(profile, "\"first\""));
        RenderableUsageModal.ResetClosed();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(new LiveProvider());
        services.AddSingleton(snapshots);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<RenderableUsageModal>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(UsageModal.Content)] = new SiteInfo { Id = "app", Name = "App", UsageInstructions = "Guide" }
            })));

        await renderer.Dispatcher.InvokeAsync(() =>
            snapshots.Publish(new object(), user, new UserProfileSnapshot(profile, "\"second\"")));
        Assert.DoesNotContain("Guide", await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        Assert.True(RenderableUsageModal.Closed);
    }

    // @spec UX-034
    [Fact]
    public async Task UsageModal_ClosesWhenTheFirstProfileArrivesWhileItIsOpen()
    {
        var snapshots = new BrowserProfileSnapshots();
        RenderableUsageModal.ResetClosed();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(new LiveProvider());
        services.AddSingleton(snapshots);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<RenderableUsageModal>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(UsageModal.Content)] = new SiteInfo { Id = "app", Name = "App", UsageInstructions = "Guide" }
            })));

        var profile = System.Text.Json.JsonSerializer.SerializeToElement(new { instanceId = "instance-a" });
        await renderer.Dispatcher.InvokeAsync(() =>
            snapshots.Publish(new object(), BrowserOfflinePreferenceTests.Alice, new UserProfileSnapshot(profile, "\"first\"")));
        Assert.DoesNotContain("Guide", await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        Assert.True(RenderableUsageModal.Closed);
    }

    // @spec UX-032 UX-034
    [Fact]
    public async Task UsageModal_ClosesOnAccountSwitchBeforeAnyProfileReadSucceeds()
    {
        await using var provider = HomeServices(new LiveProvider());
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        store.Unavailable = true;
        await using var siteRenderer = new SiteProviderRenderer(provider);
        await siteRenderer.Dispatcher.InvokeAsync(siteRenderer.ShowHome);
        await siteRenderer.Dispatcher.InvokeAsync(siteRenderer.ShowSettings);
        await siteRenderer.WaitFor(() => siteRenderer.Text().Contains("Personal sites unavailable"));

        RenderableUsageModal.ResetClosed();
        await using var modalRenderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var root = await modalRenderer.Dispatcher.InvokeAsync(() => modalRenderer.RenderComponentAsync<RenderableUsageModal>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(UsageModal.Content)] = new SiteInfo { Id = "app", Name = "App", UsageInstructions = "Guide" }
            })));

        var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
        await siteRenderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
        await siteRenderer.WaitFor(() => RenderableUsageModal.Closed);
        Assert.DoesNotContain("Guide", await modalRenderer.Dispatcher.InvokeAsync(root.ToHtmlString));
    }

    // @spec UX-016 UX-028
    [Fact]
    public async Task OfflineFilter_DefaultsOffPersistsAndRestoresEmptyCategories()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        var storage = new PreferenceStorage();
        services.AddSingleton<ILocalStorageProvider>(storage);
        AddAccountPreference(services);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new CategoryRenderer(provider);
        var sites = new[] { new SiteInfo { Id = "offline", IsAvailable = false, Categories = ["Tools"] } };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowSearch(sites);
            Assert.Contains("Hide offline apps", renderer.Text());
            Assert.True(renderer.HasOfflineFilterToolbarBetweenSearchAndCatalog());
            Assert.Contains("Tools", renderer.Text());
            await renderer.HideOffline(true);
            Assert.DoesNotContain("Tools", renderer.Text());
            Assert.Contains("Hide offline apps", renderer.Text());
            var account = await provider.GetRequiredService<UserProfileService>().GetAsync(BrowserOfflinePreferenceTests.Alice);
            Assert.True(account.Profile.GetProperty("settings").GetProperty("hideOfflineApps").GetBoolean());
            Assert.False(storage.Items.ContainsKey("hideOfflineApps"));
            await renderer.HideOffline(false);
            Assert.Contains("Tools", renderer.Text());
            await renderer.HideOffline(true);
        });
        await using var restored = new CategoryRenderer(provider);
        await restored.Dispatcher.InvokeAsync(async () =>
        {
            await restored.ShowSearch(sites);
            Assert.DoesNotContain("Tools", restored.Text());
            await restored.HideOffline(false);
            Assert.Contains("Tools", restored.Text());
        });
    }

    // @spec UX-013 UX-019
    [Fact]
    public async Task Categories_SelectBackAndFilterPreserveNavigation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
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

    // @spec UX-022
    [Fact]
    public async Task Browsing_AutomaticCountsOfflineFilteredCatalogButNotSearch()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        await using var renderer = new CategoryRenderer(provider);
        var eight = Enumerable.Range(1, 8)
            .Select(i => new SiteInfo { Id = $"site{i}", Name = $"App {(char)('I' - i)}", Categories = ["Media"] })
            .ToArray();
        var offline = new SiteInfo { Id = "offline", Name = "Offline app", IsAvailable = false, Categories = ["Tools"] };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing(eight, SiteViewMode.Automatic);
            Assert.False(renderer.HasCategoryButtons());
            Assert.Contains("Sites", renderer.Text());
            Assert.Equal(eight.Select(site => site.Name).Order(StringComparer.CurrentCultureIgnoreCase), renderer.SiteNames());

            await renderer.ShowBrowsing([.. eight, offline], SiteViewMode.Automatic);
            Assert.True(renderer.HasCategoryButtons());
            Assert.Empty(renderer.SiteNames());

            await renderer.Search("App A");
            Assert.True(renderer.HasCategoryButtons());

            await renderer.Search(string.Empty);
            await renderer.HideOffline(true);
            Assert.False(renderer.HasCategoryButtons());
            Assert.DoesNotContain("Offline app", renderer.SiteNames());
        });
    }

    // @spec UX-022
    [Fact]
    public async Task Browsing_ForcedLayoutsIgnoreCatalogSizeAndListEachSiteOnce()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        await using var renderer = new CategoryRenderer(provider);
        var many = Enumerable.Range(1, 9)
            .Select(i => new SiteInfo { Id = $"site{i}", Name = $"App {(char)('J' - i)}", Categories = ["Media", "Family"] })
            .ToArray();
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing(many, SiteViewMode.AllSites);
            Assert.False(renderer.HasCategoryButtons());
            Assert.Equal(many.Select(site => site.Name).Order(StringComparer.CurrentCultureIgnoreCase), renderer.SiteNames());

            await renderer.ShowBrowsing(many[..2], SiteViewMode.Categories);
            Assert.True(renderer.HasCategoryButtons());
            Assert.Empty(renderer.SiteNames());
        });
    }

    // @spec UX-022
    [Fact]
    public async Task Browsing_LayoutChangeDiscardsCategorySelection()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        await using var renderer = new CategoryRenderer(provider);
        var sites = new[]
        {
            new SiteInfo { Id = "photos", Name = "Photos app", Categories = ["Family"] },
            new SiteInfo { Id = "films", Name = "Films app", Categories = ["Media"] }
        };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing(sites, SiteViewMode.Categories);
            await renderer.Click("Family");
            Assert.Equal(["Photos app"], renderer.SiteNames());
            await renderer.ShowBrowsing(sites, SiteViewMode.AllSites);
            Assert.Equal(["Films app", "Photos app"], renderer.SiteNames());
            await renderer.ShowBrowsing(sites, SiteViewMode.Categories);
            Assert.Empty(renderer.SiteNames());
            Assert.True(renderer.HasCategoryButtons());
        });
    }

    // @spec UX-022
    [Fact]
    public async Task Browsing_AutomaticLayoutChangesRestoreFocusToTheRenderedView()
    {
        var jsRuntime = new NoJavaScriptRuntime();
        await using var provider = BrowsingServices(new PreferenceStorage(), jsRuntime);
        await using var renderer = new CategoryRenderer(provider);
        var sites = Enumerable.Range(1, 9)
            .Select(i => new SiteInfo { Id = $"site{i}", Name = $"App {i}", Categories = ["Tools"] })
            .ToArray();

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing(sites[..8], SiteViewMode.Automatic);
            var before = jsRuntime.FocusCalls;

            await renderer.ShowBrowsing(sites, SiteViewMode.Automatic);
            Assert.True(renderer.HasCategoryButtons());
            Assert.True(renderer.CurrentViewRequestsFocus());
            Assert.Equal(before + 1, jsRuntime.FocusCalls);

            before = jsRuntime.FocusCalls;
            await renderer.ShowBrowsing(sites[..8], SiteViewMode.Automatic);
            Assert.False(renderer.HasCategoryButtons());
            Assert.Equal(before + 1, jsRuntime.FocusCalls);
        });
    }

    // @spec UX-023
    [Fact]
    public async Task Browsing_PreferenceSavesLayoutChoicesButNotMostUsed()
    {
        var storage = new PreferenceStorage();
        await using var provider = BrowsingServices(storage);
        await using var renderer = new CategoryRenderer(provider);
        SiteViewMode? current = null;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowSelector(SiteViewMode.Automatic, mode => current = mode);
            Assert.Null(current);
            Assert.Contains("Automatic", renderer.Text());
            Assert.Contains("All sites", renderer.Text());
            Assert.Contains("Most Used", renderer.Text());

            await renderer.SelectViewMode(nameof(SiteViewMode.AllSites));
            Assert.Equal(SiteViewMode.AllSites, current);
            Assert.Equal(nameof(SiteViewMode.AllSites), storage.Items[SiteViewModeSelector.StorageKey]);

            await renderer.SelectViewMode(nameof(SiteViewMode.Frequency));
            Assert.Equal(SiteViewMode.Frequency, current);
            Assert.Equal(nameof(SiteViewMode.AllSites), storage.Items[SiteViewModeSelector.StorageKey]);

            await renderer.SelectViewMode(nameof(SiteViewMode.Categories));
            Assert.Equal(nameof(SiteViewMode.Categories), storage.Items[SiteViewModeSelector.StorageKey]);
        });

        current = null;
        await using var restored = new CategoryRenderer(provider);
        await restored.Dispatcher.InvokeAsync(() => restored.ShowSelector(SiteViewMode.Automatic, mode => current = mode));
        Assert.Equal(SiteViewMode.Categories, current);
    }

    // @spec UX-023
    [Theory]
    [InlineData(null)]
    [InlineData("Frequency")]
    [InlineData("Unknown")]
    public async Task Browsing_MissingOrInvalidPreferenceStartsAutomatic(string? saved)
    {
        var storage = new PreferenceStorage();
        if (saved is not null)
            storage.Items[SiteViewModeSelector.StorageKey] = saved;
        await using var provider = BrowsingServices(storage);
        await using var renderer = new CategoryRenderer(provider);
        SiteViewMode? current = null;
        await renderer.Dispatcher.InvokeAsync(() => renderer.ShowSelector(SiteViewMode.Automatic, mode => current = mode));
        Assert.Null(current);
    }

    private static ServiceProvider BrowsingServices(PreferenceStorage storage, NoJavaScriptRuntime? jsRuntime = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime>(jsRuntime ?? new NoJavaScriptRuntime());
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<ILocalStorageProvider>(storage);
        AddAccountPreference(services);
        return services.BuildServiceProvider();
    }

    private static void AddAccountPreference(IServiceCollection services)
    {
        services.AddSingleton<IUserProfileProvider, BrowserOfflinePreferenceTests.MemoryProfiles>();
        services.AddSingleton(new UserProfileStoreOptions { InstanceId = "instance-a" });
        services.AddScoped<UserProfileService>();
        services.AddScoped<BrowserOfflinePreference>();
        services.AddScoped<BrowserProfileSnapshots>();
        services.AddScoped<BrowserProfileObserver>();
        services.AddScoped<BrowserPersonalSites>();
        services.AddSingleton<IPreferenceMigrationStorage, BrowserOfflinePreferenceTests.MigrationStorage>();
        services.AddSingleton<AuthenticationStateProvider, PreferenceAuthenticationStateProvider>();
    }

    private sealed class PreferenceAuthenticationStateProvider : AuthenticationStateProvider
    {
        private ClaimsPrincipal user = BrowserOfflinePreferenceTests.Alice;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(user));
        public void SwitchTo(string subject)
        {
            user = UserProfileEndpointTests.Principal(subject);
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(user)));
        }

        public TaskCompletionSource<AuthenticationState> SwitchLater(string subject)
        {
            user = UserProfileEndpointTests.Principal(subject);
            var pending = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotifyAuthenticationStateChanged(pending.Task);
            return pending;
        }
    }

    // @spec UX-016 UX-024 UX-028
    [Fact]
    public async Task AccountPreference_RefreshAndIdentityChangesUpdateRenderedFiltering()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        await using var renderer = new CategoryRenderer(provider);
        var profiles = provider.GetRequiredService<UserProfileService>();
        var alice = BrowserOfflinePreferenceTests.Alice;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowSearch([new SiteInfo { Id = "offline", IsAvailable = false, Categories = ["Tools"] }]);
            await renderer.HideOffline(true);
            Assert.DoesNotContain("Tools", renderer.Text());
            var snapshot = await profiles.GetAsync(alice);
            await profiles.ResetAsync(alice, snapshot.ETag);
            await renderer.RefreshPreference();
            Assert.Contains("Tools", renderer.Text());
            await renderer.HideOffline(true);
            var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
            authentication.SwitchTo("bob");
            Assert.Contains("Tools", renderer.Text());
            authentication.SwitchTo("alice");
            Assert.DoesNotContain("Tools", renderer.Text());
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
        SiteUsageTests.AddUsage(services);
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
        SiteUsageTests.AddUsage(services);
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

        Assert.Contains("<h2", html);
        Assert.Contains("tabindex=\"-1\"", html);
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

    // @spec UX-003
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SiteProvider_ShowsPrivateSitesOnlyInPrivateBrowsing(bool isPrivateBrowsing)
    {
        var digitalFortress = new LiveProvider();
        digitalFortress.Update(
            new SiteInfo { Id = "photos", Name = "Photos" },
            new SiteInfo { Id = "secret", Name = "Secret", IsPrivate = true });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<IDigitalFortressProvider>(digitalFortress);
        services.AddSingleton<IClientBrowserSession>(new TestBrowserSession { IsPrivate = isPrivateBrowsing });
        AddAccountPreference(services);
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<AuthenticationStateProvider, AnonymousAuthenticationStateProvider>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new SiteProviderRenderer(provider);

        await renderer.Dispatcher.InvokeAsync(renderer.Show);
        await renderer.WaitFor(() => renderer.State() is null && renderer.Text().Contains("Photos"));

        Assert.Equal(isPrivateBrowsing, renderer.Text().Contains("Secret"));
    }

    // @spec UX-004
    [Theory]
    [InlineData(null, false)]
    [InlineData("203.0.113.10", true)]
    public async Task InternalCard_IsVisibleButBlockedForRemoteConnections(string? remoteIp, bool blocked)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var site = new SiteInfo
        {
            Id = "nas", Name = "NAS", IsInternal = true, Url = "https://nas.example",
            Apps = [new SiteApp { Name = "Files", Scheme = "files://", StoreId = "id" }]
        };
        RenderFragment card = builder =>
        {
            builder.OpenComponent<SiteCard>(0);
            builder.AddAttribute(1, nameof(SiteCard.Site), site);
            builder.CloseComponent();
        };

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<CascadingValue<string?>>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(CascadingValue<string?>.Name)] = "RemoteIP",
                    [nameof(CascadingValue<string?>.Value)] = remoteIp,
                    [nameof(CascadingValue<string?>.ChildContent)] = card
                }));
            return result.ToHtmlString();
        });

        Assert.Contains("NAS", html);
        Assert.Equal(blocked, html.Contains("Remote Connection Required"));
        Assert.Equal(blocked ? 2 : 0, Regex.Matches(html, "<(?:button|fluent-button)[^>]*disabled").Count);
        Assert.Equal(!blocked, html.Contains("cursor: pointer"));
    }

    // @spec UX-018 UX-019 UX-020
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
        AddAccountPreference(services);
        SiteUsageTests.AddUsage(services);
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

    // @spec UX-020 UX-035
    [Fact]
    public async Task SiteProvider_DoesNotReportAnEmptyCatalogWhenBothSourcesAreUnavailable()
    {
        var catalog = new LiveProvider();
        catalog.Fail();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        store.Unavailable = true;
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.State() == "unavailable");
        Assert.DoesNotContain("No Sites Available", await renderer.Dispatcher.InvokeAsync(renderer.Text));
        Assert.DoesNotContain("no sites configured", await renderer.Dispatcher.InvokeAsync(renderer.Text));

        store.Unavailable = false;
        catalog.Update();
        store.Notify(new("https://identity.test", "alice"));
        await renderer.WaitFor(() => renderer.State() is null &&
            provider.GetRequiredService<BrowserPersonalSites>().IsLoaded &&
            renderer.Text().Contains("No Sites Available"));
    }

    // @spec UX-025 UX-027 SITE-040 SITE-043
    [Fact]
    public async Task PersonalSites_KeepSourceQualifiedIdentityCategoriesAndNoClickCounts()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        SiteUsageTests.AddUsage(services, new Dictionary<string, int> { ["managed:shared"] = 5 });
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<ILocalStorageProvider>(new PreferenceStorage());
        AddAccountPreference(services);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<BrowserSiteUsage>().RefreshAsync(BrowserOfflinePreferenceTests.Alice);
        await using var renderer = new CategoryRenderer(provider);
        var managed = new SiteInfo { Id = "shared", Name = "Managed app", Categories = ["Media"] };
        var personal = new SiteInfo { Id = "shared", Name = "Personal app", Source = SiteSource.Personal, Categories = ["media"] };
        var uncategorized = new SiteInfo { Id = "other", Name = "Loose app", Source = SiteSource.Personal };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing([managed, personal, uncategorized], SiteViewMode.AllSites);
            Assert.Equal(["Loose app", "Managed app", "Personal app"], renderer.SiteNames());
            Assert.Contains("Personal", renderer.Text());

            await renderer.ShowBrowsing([managed, personal, uncategorized], SiteViewMode.Frequency);
            Assert.Equal(["Managed app", "Loose app", "Personal app"], renderer.SiteNames());
        });
        await using var categories = new CategoryRenderer(provider);
        await categories.Dispatcher.InvokeAsync(async () =>
        {
            await categories.Show([managed, personal, uncategorized]);
            await categories.Click("Media");
            Assert.Equal(["Managed app"], categories.SiteNames());
            await categories.Click(null);
            await categories.Click("media");
            Assert.Equal(["Personal app"], categories.SiteNames());
            await categories.Click(null);
            await categories.Click("Other");
            Assert.Equal(["Loose app"], categories.SiteNames());
        });
    }

    // @spec UX-020 UX-027 UX-029 UX-030 UX-041
    [Fact]
    public async Task SiteProvider_ComposesPersonalSitesIndependentlyOfTheManagedCatalog()
    {
        var digitalFortress = new LiveProvider();
        await using var provider = HomeServices(digitalFortress);
        var profiles = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        await using var renderer = new SiteProviderRenderer(provider);

        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Photos"));
        Assert.False(await renderer.Dispatcher.InvokeAsync(renderer.HasPersonalSitesManager));
        Assert.Equal(["Photos"], await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));

        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => renderer.Text().Contains("Add personal site"));
        Assert.True(await renderer.Dispatcher.InvokeAsync(renderer.HasPersonalSitesManager));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Add personal site"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("Name", "Notes"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("URL", "https://notes.example/"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Save personal site"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Notes"));
        Assert.Contains("Photos", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));

        digitalFortress.Fail();
        await renderer.WaitFor(() => renderer.State() == "unavailable" && !renderer.SiteNames().Contains("Photos"));
        Assert.Equal(["Notes"], await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
        Assert.False(await renderer.Dispatcher.InvokeAsync(renderer.HasPersonalSitesManager));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => renderer.Text().Contains("Add personal site"));
        Assert.True(await renderer.Dispatcher.InvokeAsync(renderer.HasPersonalSitesManager));

        digitalFortress.Update(new SiteInfo { Id = "films", Name = "Films" });
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.State() is null && renderer.SiteNames().Contains("Films"));
        Assert.Contains("Notes", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));

        profiles.Unavailable = true;
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Refresh personal sites"));
        await renderer.WaitFor(() => renderer.Text().Contains("unavailable"));

        profiles.Unavailable = false;
        digitalFortress.Update();
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Refresh personal sites"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Notes"));

        var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
        await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
        await renderer.WaitFor(() => renderer.SiteNames().Length == 0);
    }

    // @spec UX-020 UX-029
    [Fact]
    public async Task SiteProvider_HidesPreviousAccountSitesUntilTheNewAccountLoads()
    {
        var digitalFortress = new LiveProvider();
        await using var provider = HomeServices(digitalFortress);
        var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Photos"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => renderer.Text().Contains("Add personal site"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Add personal site"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("Name", "Notes"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("URL", "https://notes.example/"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Save personal site"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Notes") && renderer.SiteNames().Contains("Photos"));

        var catalog = new TaskCompletionSource();
        digitalFortress.Gate = catalog.Task;
        await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
        await renderer.WaitFor(() => renderer.State() == "loading");
        Assert.Empty(await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
        catalog.SetResult();
        await renderer.WaitFor(() => renderer.SiteNames().SequenceEqual(["Photos"]));

        digitalFortress.Gate = null;
        var stale = await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchLater("alice"));
        await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
        await renderer.WaitFor(() => renderer.SiteNames().SequenceEqual(["Photos"]));
        stale.SetResult(new AuthenticationState(BrowserOfflinePreferenceTests.Alice));
        await Task.Delay(200);
        Assert.Equal(["Photos"], await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
    }

    // @spec UX-025 UX-030 UX-041
    [Fact]
    public async Task PersonalSites_DraftFieldsAreReadOnlyWhileSaving()
    {
        var digitalFortress = new LiveProvider();
        await using var provider = HomeServices(digitalFortress);
        var profiles = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Photos"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => renderer.Text().Contains("Add personal site"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Add personal site"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("Name", "Notes"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Type("URL", "https://notes.example/"));
        Assert.False(await renderer.Dispatcher.InvokeAsync(() => renderer.InputDisabled("Name")));

        var write = new TaskCompletionSource();
        profiles.WriteGate = write.Task;
        _ = renderer.Dispatcher.InvokeAsync(() => renderer.Click("Save personal site"));
        await renderer.WaitFor(() => renderer.Text().Contains("Saving or loading personal sites"));
        foreach (var label in new[] { "Name", "URL", "Description", "Icon", "Categories" })
            Assert.True(await renderer.Dispatcher.InvokeAsync(() => renderer.InputDisabled(label)), label);
        write.SetResult();
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Notes"));
    }

    // @spec UX-031 UX-034 AUTH-040
    [Fact]
    public async Task BrowserProfileChangesUpdateSearchAndOfflineFilteringWithoutChangingTheCatalog()
    {
        var catalog = new LiveProvider();
        catalog.Update(
            new SiteInfo { Id = "photos", Name = "Photos", Categories = ["Media"] },
            new SiteInfo { Id = "offline", Name = "Offline app", IsAvailable = false, Categories = ["Tools"] });
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var user = BrowserOfflinePreferenceTests.Alice;
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Offline app"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Search("notes"));

        var current = await service.GetAsync(user);
        var created = await service.CreateSiteAsync(user, current.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                name = "Notes", url = "https://notes.example/", categories = new[] { "Work" }
            }));
        await service.PatchAsync(user, created.Snapshot.ETag, BrowserOfflinePreferenceTests.Patch(true));
        store.Notify(new("https://identity.test", "alice"));
        await renderer.WaitFor(() => renderer.SiteNames().SequenceEqual(["Notes"]));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Search(string.Empty));
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Photos") && !renderer.SiteNames().Contains("Offline app"));
        Assert.Contains("Notes", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
        Assert.DoesNotContain((await catalog.GetSiteDetailsAsync()).Sites, site => site.Source == SiteSource.Personal);
    }

    // @spec UX-019 UX-034
    [Fact]
    public async Task BrowserLiveSiteChangesReconcileCategorySelectionAndMostUsed()
    {
        var catalog = new LiveProvider();
        catalog.Update(new SiteInfo { Id = "photos", Name = "Photos", Categories = ["Media"] });
        await using var provider = HomeServices(catalog, new Dictionary<string, int> { ["managed:photos"] = 5 });
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var user = BrowserOfflinePreferenceTests.Alice;
        var initial = await service.GetAsync(user);
        var created = await service.CreateSiteAsync(user, initial.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                name = "Notes", url = "https://notes.example/", categories = new[] { "Work" }
            }));
        var id = created.Site.GetProperty("id").GetString()!;
        await using var categories = new SiteProviderRenderer(provider);
        await categories.Dispatcher.InvokeAsync(() => categories.ShowHome(SiteViewMode.Categories));
        await categories.WaitFor(() => categories.Text().Contains("Work"));
        await categories.Dispatcher.InvokeAsync(() => categories.ClickCategory("Work"));
        Assert.Equal(["Notes"], await categories.Dispatcher.InvokeAsync(categories.SiteNames));

        await service.PatchAsync(user, created.Snapshot.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                sites = new Dictionary<string, object> { [id] = new { name = "Renamed", categories = new[] { "Media" } } }
            }));
        store.Notify(new("https://identity.test", "alice"));
        await categories.WaitFor(() => categories.Text().Contains("Media") && !categories.Text().Contains("Back to categories"));
        await categories.Dispatcher.InvokeAsync(() => categories.ClickCategory("Media"));
        Assert.Equal(["Photos", "Renamed"], (await categories.Dispatcher.InvokeAsync(categories.SiteNames)).OrderBy(name => name));

        await using var frequency = new SiteProviderRenderer(provider);
        await frequency.Dispatcher.InvokeAsync(() => frequency.ShowHome(SiteViewMode.Frequency));
        await frequency.WaitFor(() => frequency.SiteNames().Contains("Renamed"));
        Assert.Equal(["Photos", "Renamed"], await frequency.Dispatcher.InvokeAsync(frequency.SiteNames));
        var latest = await service.GetAsync(user);
        await service.PatchAsync(user, latest.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                sites = new Dictionary<string, object> { [id] = new { name = "Live rename" } }
            }));
        store.Notify(new("https://identity.test", "alice"));
        await frequency.WaitFor(() => frequency.SiteNames().Contains("Live rename"));
        Assert.Equal(["Photos", "Live rename"], await frequency.Dispatcher.InvokeAsync(frequency.SiteNames));
    }

    // @spec UX-031 UX-032 AUTH-040
    [Fact]
    public async Task BrowserSubscribesBeforeInitialReadAndRechecksAWriteDuringThatRead()
    {
        var catalog = new LiveProvider();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var user = BrowserOfflinePreferenceTests.Alice;
        await using var renderer = new SiteProviderRenderer(provider);
        store.PauseNextRead();
        var loading = renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await store.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.True(store.Subscriptions > 0, "The browser must subscribe before reading the profile.");
            var current = await service.GetAsync(user);
            await service.CreateSiteAsync(user, current.ETag,
                System.Text.Json.JsonSerializer.SerializeToElement(new { name = "Racing site", url = "https://race.example/" }));
            store.Notify(new("https://identity.test", "alice"));
        }
        finally
        {
            store.ReleaseRead();
        }
        await loading;
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Racing site"));
    }

    // @spec UX-031 UX-032
    [Fact]
    public async Task BrowserDiscardsLateReadsAndNotificationsAfterAccountSwitchAndDisposal()
    {
        var catalog = new LiveProvider();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var alice = BrowserOfflinePreferenceTests.Alice;
        var bob = UserProfileEndpointTests.Principal("bob");
        var a = await service.GetAsync(alice);
        await service.CreateSiteAsync(alice, a.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new { name = "Alice site", url = "https://alice.example/" }));
        var b = await service.GetAsync(bob);
        await service.CreateSiteAsync(bob, b.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new { name = "Bob site", url = "https://bob.example/" }));
        var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Alice site"));

        store.PauseNextRead();
        store.Notify(new("https://identity.test", "alice"));
        await store.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
        await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Bob site"));
        store.ReleaseRead();
        store.Notify(new("https://identity.test", "alice"));
        await Task.Delay(350);
        Assert.DoesNotContain("Alice site", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
        Assert.Contains("Bob site", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));

        await ((IAsyncDisposable)renderer).DisposeAsync();
        var reads = store.Reads;
        store.Notify(new("https://identity.test", "bob"));
        await Task.Delay(350);
        Assert.Equal(reads, store.Reads);
    }

    // @spec UX-028 UX-032
    [Fact]
    public async Task BrowserAccountSwitchDoesNotInvalidateReplacementToolbarPreferenceLoad()
    {
        await using var provider = HomeServices(new LiveProvider());
        var preference = provider.GetRequiredService<BrowserOfflinePreference>();
        var storage = (BrowserOfflinePreferenceTests.MigrationStorage)provider.GetRequiredService<IPreferenceMigrationStorage>();
        var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => preference.IsLoaded && !preference.IsBusy);
        var oldToolbar = await renderer.Dispatcher.InvokeAsync(renderer.Toolbar);
        Assert.NotNull(oldToolbar);

        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.BeforeClaim = () =>
        {
            captured.TrySetResult();
            return release.Task;
        };
        try
        {
            await renderer.Dispatcher.InvokeAsync(() => authentication.SwitchTo("bob"));
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotSame(oldToolbar, await renderer.Dispatcher.InvokeAsync(renderer.Toolbar));
        }
        finally
        {
            release.TrySetResult();
        }

        var bob = UserProfileEndpointTests.Principal("bob");
        await renderer.WaitFor(() => preference.IsFor(bob) && preference.IsLoaded && !preference.IsBusy);
        Assert.True(await renderer.Dispatcher.InvokeAsync(renderer.PreferenceControlsEnabled));
    }

    // @spec UX-031 UX-034
    [Fact]
    public async Task BrowserDoesNotReplaceALocalWriteWithAnOlderInFlightRead()
    {
        await using var provider = HomeServices(new LiveProvider());
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var personal = provider.GetRequiredService<BrowserPersonalSites>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => personal.IsLoaded);

        store.PauseNextRead();
        store.Notify(new("https://identity.test", "alice"));
        await store.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            personal.BeginAdd();
            personal.Draft!.Name = "Local write";
            personal.Draft.Url = "https://local.example/";
            Assert.True(await personal.SaveAsync());
        });
        store.ReleaseRead();
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Local write"));
        await Task.Delay(350);
        Assert.Contains("Local write", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
    }

    // @spec UX-033 UX-035
    [Fact]
    public async Task BrowserPreservesAnUnsavedPreferenceThroughIndependentSourceFailures()
    {
        var catalog = new LiveProvider();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var preference = provider.GetRequiredService<BrowserOfflinePreference>();
        var user = BrowserOfflinePreferenceTests.Alice;
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.Text().Contains("Hide offline apps") && preference.IsLoaded);

        store.FailBeforeCommit = true;
        await renderer.Dispatcher.InvokeAsync(() => renderer.HideOffline(true));
        Assert.True(preference.IsUnsaved);
        store.FailBeforeCommit = false;
        var old = await service.GetAsync(user);
        await service.CreateSiteAsync(user, old.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new { name = "Remote", url = "https://remote.example/" }));
        catalog.Fail();
        store.Unavailable = true;
        store.Notify(new("https://identity.test", "alice"));
        await renderer.WaitFor(() => renderer.State() == "unavailable" && !personalLoaded());
        Assert.True(preference.IsUnsaved);
        Assert.True(preference.Value);

        store.Unavailable = false;
        store.SetMonitoring(false);
        store.SetMonitoring(true);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Remote") && preference.IsLoaded);
        Assert.True(preference.IsUnsaved);
        Assert.True(preference.Value);
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Retry save"));
        Assert.True(preference.IsUnsaved);
        Assert.Contains("changed", preference.Error);
        await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Retry save"));
        Assert.False(preference.IsUnsaved);

        bool personalLoaded() => provider.GetRequiredService<BrowserPersonalSites>().IsLoaded;
    }

    // @spec UX-031 UX-035
    [Fact]
    public async Task BrowserReportsNotificationAndProfileFailuresIndependentlyOfTheManagedCatalog()
    {
        var catalog = new LiveProvider();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var service = provider.GetRequiredService<UserProfileService>();
        var user = BrowserOfflinePreferenceTests.Alice;
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Photos"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);

        store.SetMonitoring(false);
        await renderer.WaitFor(() => renderer.Text().Contains("Live profile updates are unavailable"));
        var current = await service.GetAsync(user);
        await service.CreateSiteAsync(user, current.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new { name = "Recovered site", url = "https://recover.example/" }));
        store.SetMonitoring(true);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.SiteNames().Contains("Recovered site"));

        store.Unavailable = true;
        store.Notify(new("https://identity.test", "alice"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => renderer.Text().Contains("Personal sites unavailable"));
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        Assert.Contains("Photos", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));

        catalog.Fail();
        store.Unavailable = false;
        store.SetMonitoring(false);
        store.SetMonitoring(true);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => renderer.State() == "unavailable" && renderer.SiteNames().Contains("Recovered site"));
        Assert.DoesNotContain("Photos", await renderer.Dispatcher.InvokeAsync(renderer.SiteNames));
    }

    // @spec UX-031 UX-035
    [Fact]
    public async Task BrowserReportsMonitorFailureWhileAProfileReadIsStillPending()
    {
        await using var provider = HomeServices(new LiveProvider());
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => provider.GetRequiredService<BrowserPersonalSites>().IsLoaded);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        store.PauseNextRead();
        store.Notify(new("https://identity.test", "alice"));
        await store.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            store.SetMonitoring(false);
            await renderer.WaitFor(() => renderer.Text().Contains("Live profile updates are unavailable"));
            store.Unavailable = false;
            await renderer.Dispatcher.InvokeAsync(() => renderer.Click("Refresh personal sites"));
            await renderer.WaitFor(() => provider.GetRequiredService<BrowserPersonalSites>().IsLoaded &&
                renderer.Text().Contains("Live profile updates are unavailable"));
        }
        finally
        {
            store.ReleaseRead();
        }
    }

    // @spec UX-035
    [Fact]
    public async Task BrowserClearsInitialPreferenceFailureAfterNotificationRecovery()
    {
        await using var provider = HomeServices(new LiveProvider());
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var preference = provider.GetRequiredService<BrowserOfflinePreference>();
        store.Unavailable = true;
        store.SetMonitoring(false);
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);
        await renderer.WaitFor(() => preference.Error is not null &&
            renderer.Text().Contains("Live profile updates are unavailable"));

        store.Unavailable = false;
        store.SetMonitoring(true);
        await renderer.WaitFor(() => preference.IsLoaded);
        Assert.Null(preference.Error);
    }

    // @spec UX-035
    [Fact]
    public async Task BrowserReportsMonitorFailureWhenBothProfileAndCatalogAreUnavailable()
    {
        var catalog = new LiveProvider();
        await using var provider = HomeServices(catalog);
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => provider.GetRequiredService<BrowserPersonalSites>().IsLoaded);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowSettings);

        catalog.Fail();
        store.Unavailable = true;
        store.Notify(new("https://identity.test", "alice"));
        await renderer.WaitFor(() => renderer.State() == "unavailable" &&
            !provider.GetRequiredService<BrowserPersonalSites>().IsLoaded);
        store.SetMonitoring(false);
        await renderer.WaitFor(() => renderer.Text().Contains("Live profile updates are unavailable"));
    }

    // @spec UX-031
    [Fact]
    public async Task BrowserCoalescesABurstOfInvalidationsIntoBoundedReads()
    {
        await using var provider = HomeServices(new LiveProvider());
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        await using var renderer = new SiteProviderRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(renderer.ShowHome);
        await renderer.WaitFor(() => provider.GetRequiredService<BrowserPersonalSites>().IsLoaded);
        await Task.Delay(350);
        var before = store.Reads;
        for (var index = 0; index < 10_000; index++)
            store.Notify(new("https://identity.test", "alice"));
        await renderer.WaitFor(() => store.Reads > before);
        await Task.Delay(600);
        Assert.InRange(store.Reads - before, 1, 3);
    }

    private static ServiceProvider HomeServices(LiveProvider digitalFortress, IReadOnlyDictionary<string, int>? usage = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        services.AddSingleton<IClientBrowserSession, TestBrowserSession>();
        SiteUsageTests.AddUsage(services, usage);
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<ILocalStorageProvider>(new PreferenceStorage());
        services.AddSingleton<IDigitalFortressProvider>(digitalFortress);
        AddAccountPreference(services);
        return services.BuildServiceProvider();
    }

    // @spec UX-014
    [Fact]
    public async Task BrandMark_RendersDecorativeIcon()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<BrandMark>()).ToHtmlString());

        Assert.Matches("<img[^>]*src=\"icon\\.svg\"[^>]*>", html);
        Assert.Matches("<img[^>]*\\salt(=\"\")?[\\s/>]", html);
        Assert.Contains("aria-hidden=\"true\"", html);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://digital-fortress.test/", "https://digital-fortress.test/");

        protected override void NavigateToCore(string uri, bool forceLoad) => throw new NotSupportedException();
    }

    private sealed class TestMarkdownConverter : IMarkdownConverter
    {
        public string Convert(SiteInfo info, string markdown) => markdown;
    }

    private sealed class RenderableUsageModal : UsageModal
    {
        public static bool Closed { get; private set; }

        public static void ResetClosed() => Closed = false;

        // The real dialog host normally supplies the dialog instance.
        protected override Task OnInitializedAsync() => Task.CompletedTask;

        protected override Task CloseDialogAsync()
        {
            Closed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class NoJavaScriptRuntime : IJSRuntime
    {
        public int FocusCalls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "Blazor._internal.domWrapper.focus")
            {
                FocusCalls++;
                return ValueTask.FromResult(default(TValue)!);
            }
            if (identifier is "Microsoft.FluentUI.Blazor.Utilities.Attributes.observeAttributeChange" or
                "Microsoft.FluentUI.Blazor.Components.TextInput.attachImmediateEvent" or
                "Microsoft.FluentUI.Blazor.Utilities.Attributes.copyToShadow" or
                "Microsoft.FluentUI.Blazor.Components.Select.Initialize")
                return ValueTask.FromResult(default(TValue)!);
            throw new NotSupportedException($"Rendering must not invoke other JavaScript: {identifier}.");
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new NotSupportedException("Static rendering must not invoke JavaScript.");
    }

#pragma warning disable BL0006 // Exercise actual component events without introducing another test framework.
    private sealed class PreferenceStorage : ILocalStorageProvider
    {
        public object? Saved { get; private set; }
        public Dictionary<string, object?> Items { get; } = [];
        public Task<T?> GetItemAsync<T>(string key) => Task.FromResult(Items.GetValueOrDefault(key) is T value ? value : default);
        public Task SetItemAsync<T>(string key, T value) { Saved = Items[key] = value; return Task.CompletedTask; }
        public Task RemoveItemAsync(string key) => throw new NotSupportedException();
        public Task ClearAsync() => throw new NotSupportedException();
        public Task<string[]> GetKeysAsync() => throw new NotSupportedException();
        public Task<bool> HasKeyAsync(string key) => throw new NotSupportedException();
    }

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

        public Task ShowSearch(SiteInfo[] sites)
        {
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteSearchBar)));
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteSearchBar.Sites)] = sites,
                    [nameof(SiteSearchBar.ChildContent)] = (RenderFragment<IEnumerable<SiteInfo>>)(filtered => builder =>
                    {
                        builder.OpenComponent<SiteCategoryView>(0);
                        builder.AddAttribute(1, nameof(SiteCategoryView.Sites), filtered);
                        builder.CloseComponent();
                    })
                }));
        }

        public Task ShowBrowsing(SiteInfo[] sites, SiteViewMode mode)
        {
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteSearchBar)));
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteSearchBar.Sites)] = sites,
                    [nameof(SiteSearchBar.ChildContent)] = (RenderFragment<IEnumerable<SiteInfo>>)(filtered => builder =>
                    {
                        builder.OpenComponent<SiteBrowsingView>(0);
                        builder.AddAttribute(1, nameof(SiteBrowsingView.Sites), filtered);
                        builder.AddAttribute(2, nameof(SiteBrowsingView.Mode), mode);
                        builder.CloseComponent();
                    })
                }));
        }

        public Task ShowSelector(SiteViewMode mode, Action<SiteViewMode> changed)
        {
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteViewModeSelector)));
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(SiteViewModeSelector.CurrentMode)] = mode,
                    [nameof(SiteViewModeSelector.CurrentModeChanged)] = EventCallback.Factory.Create(new object(), changed)
                }));
        }

        public Task SelectViewMode(string value)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentSelect<string, string>);
            return ((FluentSelect<string, string>)control.Component).ValueChanged.InvokeAsync(value);
        }

        public Task Search(string query)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(FluentTextInput));
            return ((FluentTextInput)control.Component).ValueChanged.InvokeAsync(query);
        }

        public bool HasCategoryButtons() => Frames(rootId!.Value).Any(frame =>
            frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "data-category");

        public bool CurrentViewRequestsFocus() => Frames(rootId!.Value).Any(frame =>
            frame.FrameType == RenderTreeFrameType.Component
            && (frame.Component is SiteCategoryView { FocusOnRender: true }
                || frame.Component is SiteGrid { FocusOnRender: true }));

        public string[] SiteNames() => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component && frame.Component is SiteCard)
            .Select(frame => ((SiteCard)frame.Component).Site.Name)
            .ToArray();

        public Task HideOffline(bool value)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(FluentSwitch));
            return ((FluentSwitch)control.Component).ValueChanged.InvokeAsync(value);
        }

        public Task RefreshPreference()
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentButton button
                && button.ChildContent is not null
                && Frames(frame.ComponentId).Any(child => child.FrameType == RenderTreeFrameType.Text
                    && child.TextContent == "Refresh preference"));
            return ((FluentButton)control.Component).OnClick.InvokeAsync();
        }

        public bool HasOfflineFilterToolbarBetweenSearchAndCatalog()
        {
            var frames = GetCurrentRenderTreeFrames(rootId!.Value);
            var searchIndex = Array.FindIndex(frames.Array, 0, frames.Count, frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(FluentTextInput));
            var catalogIndex = Array.FindIndex(frames.Array, 0, frames.Count, frame =>
                frame.FrameType == RenderTreeFrameType.Component && (frame.ComponentType == typeof(SiteCategoryView)
                    || frame.ComponentType == typeof(CascadingValue<IEnumerable<SiteInfo>>)));
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "div")
                    continue;
                var descendants = frames.Array.Skip(i + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                var attributes = descendants.TakeWhile(item => item.FrameType == RenderTreeFrameType.Attribute);
                if (attributes.Any(item => item.AttributeName == "class" && Equals(item.AttributeValue, "catalog-toolbar")))
                    return searchIndex >= 0 && searchIndex < i && catalogIndex >= i + frame.ElementSubtreeLength
                        && descendants.Any(item => item.FrameType == RenderTreeFrameType.Component && item.ComponentType == typeof(FluentSwitch));
            }
            return false;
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

        public Task? Gate { get; set; }

        public async ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default)
        {
            if (Gate is { } gate) await gate;
            return Volatile.Read(ref _details) ?? throw new DigitalFortressCatalogUnavailableException("down");
        }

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
        public bool IsPrivate { get; init; }
        public Task OpenUrlInNewTabAsync(string url) => throw new NotSupportedException();
        public Task<bool> LaunchAppUrlAsync(string url) => throw new NotSupportedException();
        public Task<BrowserInfo> GetBrowserInfoAsync() => Task.FromResult(new BrowserInfo
        {
            Browser = "Test",
            BrowserVersion = "1",
            PlatformVersion = "1",
            Architecture = "x64",
            IsMobile = false,
            IsPrivate = IsPrivate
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
            ElementReferenceContext = new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>());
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

        public Task ShowHome() => ShowHome(SiteViewMode.Automatic);

        public Task ShowHome(SiteViewMode mode)
        {
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteProvider)));
            RenderFragment<DigitalFortressDetails> content = _ => builder =>
            {
                builder.OpenComponent<CascadingValue<SiteViewMode>>(0);
                builder.AddAttribute(1, nameof(CascadingValue<SiteViewMode>.Name), "CurrentViewMode");
                builder.AddAttribute(2, nameof(CascadingValue<SiteViewMode>.Value), mode);
                builder.AddAttribute(3, nameof(CascadingValue<SiteViewMode>.ChildContent), (RenderFragment)(child =>
                {
                    child.OpenComponent<Home>(0);
                    child.CloseComponent();
                }));
                builder.CloseComponent();
            };
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(SiteProvider.ChildContent)] = content }));
        }

        public Task ShowSettings()
        {
            var settingsType = typeof(Home).Assembly.GetType("DigitalFortress.Web.Components.Pages.Settings")
                ?? throw new InvalidOperationException("The Settings page is missing.");
            rootId ??= AssignRootComponentId(InstantiateComponent(typeof(SiteProvider)));
            RenderFragment<DigitalFortressDetails> content = _ => builder =>
            {
                builder.OpenComponent(0, settingsType);
                builder.CloseComponent();
            };
            return RenderRootComponentAsync(rootId.Value, ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(SiteProvider.ChildContent)] = content }));
        }

        public string[] SiteNames() => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component && frame.Component is SiteCard)
            .Select(frame => ((SiteCard)frame.Component).Site.Name)
            .ToArray();

        public bool HasPersonalSitesManager() => Frames(rootId!.Value)
            .Any(frame => frame.FrameType == RenderTreeFrameType.Component && frame.Component is PersonalSitesManager);

        public SiteSearchBar? Toolbar() => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component)
            .Select(frame => frame.Component)
            .OfType<SiteSearchBar>()
            .SingleOrDefault();

        public bool PreferenceControlsEnabled()
        {
            var frames = Frames(rootId!.Value).ToArray();
            var toggle = frames.Where(frame => frame.FrameType == RenderTreeFrameType.Component)
                .Select(frame => frame.Component).OfType<FluentSwitch>().Single();
            var refresh = frames.Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentButton button
                && button.ChildContent is not null
                && Frames(frame.ComponentId).Any(child => child.FrameType == RenderTreeFrameType.Text
                    && child.TextContent == "Refresh preference"));
            return toggle.Disabled != true && !((FluentButton)refresh.Component).Disabled;
        }

        public Task Click(string text)
        {
            var control = Frames(rootId!.Value).First(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentButton button
                && button.ChildContent is not null
                && Frames(frame.ComponentId).Any(child => child.FrameType == RenderTreeFrameType.Text
                    && child.TextContent == text));
            return ((FluentButton)control.Component).OnClick.InvokeAsync();
        }

        public Task Type(string label, string value)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentTextInput { Label: var text }
                && text == label);
            return ((FluentTextInput)control.Component).ValueChanged.InvokeAsync(value);
        }

        public bool InputDisabled(string label) => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component)
            .Select(frame => frame.Component)
            .OfType<FluentTextInput>()
            .Single(input => input.Label == label).Disabled == true;

        public Task Search(string value)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component &&
                frame.Component is FluentTextInput input && input.Placeholder?.StartsWith("Search sites") == true);
            return ((FluentTextInput)control.Component).ValueChanged.InvokeAsync(value);
        }

        public Task HideOffline(bool value)
        {
            var control = Frames(rootId!.Value).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(FluentSwitch));
            return ((FluentSwitch)control.Component).ValueChanged.InvokeAsync(value);
        }

        public Task ClickCategory(string category)
        {
            var frames = Frames(rootId!.Value).ToArray();
            for (var index = 0; index < frames.Length; index++)
            {
                if (frames[index].FrameType != RenderTreeFrameType.Element || frames[index].ElementName != "button")
                    continue;
                var attributes = frames.Skip(index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray();
                if (!attributes.Any(frame => frame.AttributeName == "data-category" && Equals(frame.AttributeValue, category)))
                    continue;
                return DispatchEventAsync(attributes.Single(frame => frame.AttributeName == "onclick").AttributeEventHandlerId,
                    null, new MouseEventArgs());
            }
            throw new InvalidOperationException($"Category button not found: {category}");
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

public sealed class BrandIconTests : IClassFixture<DigitalFortressWebApplicationFactory>
{
    private readonly DigitalFortressWebApplicationFactory _factory;

    public BrandIconTests(DigitalFortressWebApplicationFactory factory)
    {
        _factory = factory;
    }

    // @spec UX-014 CLIENT-057
    [Fact]
    public async Task Icons_AreLinkedAndServedAnonymously()
    {
        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var page = await client.GetStringAsync("/auth/signed-out");
        Assert.Matches("<link[^>]*rel=\"icon\"[^>]*type=\"image/svg\\+xml\"[^>]*href=\"icon\\.svg\"", page);
        Assert.Matches("<link[^>]*rel=\"icon\"[^>]*type=\"image/png\"[^>]*href=\"favicon\\.png\"", page);
        Assert.Matches("<link[^>]*rel=\"apple-touch-icon\"[^>]*href=\"apple-touch-icon\\.png\"", page);
        Assert.Matches("<link[^>]*rel=\"manifest\"[^>]*href=\"manifest\\.webmanifest\"", page);

        var svg = await client.GetByteArrayAsync("/icon.svg");
        var source = await File.ReadAllBytesAsync(Path.Combine(RepositoryRoot(), "DigitalFortress.Client", "src-tauri", "icon-source", "app-icon.svg"));
        Assert.Equal(source, svg);

        Assert.Equal((32, 32), PngSize(await client.GetByteArrayAsync("/favicon.png")));
        Assert.Equal((180, 180), PngSize(await client.GetByteArrayAsync("/apple-touch-icon.png")));

        using var manifest = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/manifest.webmanifest"));
        var root = manifest.RootElement;
        Assert.Equal("Digital Fortress", root.GetProperty("name").GetString());
        Assert.Equal("browser", root.GetProperty("display").GetString());
        var icons = root.GetProperty("icons").EnumerateArray()
            .Select(icon => (
                Src: icon.GetProperty("src").GetString()!,
                Sizes: icon.GetProperty("sizes").GetString(),
                Purpose: icon.TryGetProperty("purpose", out var purpose) ? purpose.GetString() : "any"))
            .ToArray();
        Assert.Contains(icons, icon => icon is { Sizes: "192x192", Purpose: "any" });
        Assert.Contains(icons, icon => icon is { Sizes: "512x512", Purpose: "any" });
        Assert.Contains(icons, icon => icon is { Sizes: "512x512", Purpose: "maskable" });
        foreach (var icon in icons)
        {
            var size = int.Parse(icon.Sizes!.Split('x')[0]);
            Assert.Equal((size, size), PngSize(await client.GetByteArrayAsync("/" + icon.Src)));
        }
    }

    private static (int Width, int Height) PngSize(byte[] png)
    {
        Assert.True(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "Not a PNG.");
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)),
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DigitalFortress.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
