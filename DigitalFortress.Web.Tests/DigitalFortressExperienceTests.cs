using System.Text.Json;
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
    // @spec UX-015
    [Fact]
    public async Task OfflineCard_ShowsStatusAndDisabledLaunchesButKeepsGuide()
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
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(new LiveProvider());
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
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<IMarkdownConverter, TestMarkdownConverter>();
        services.AddSingleton<IDigitalFortressProvider>(liveProvider);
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

    // @spec UX-016 UX-028
    [Fact]
    public async Task OfflineFilter_DefaultsOffPersistsAndRestoresEmptyCategories()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddClientBrowserSession();
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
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
        services.AddScoped<ISiteClickTracker, LocalStorageSiteClickTracker>();
        services.AddSingleton<IJSRuntime>(jsRuntime ?? new NoJavaScriptRuntime());
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddSingleton<ILocalStorageProvider>(storage);
        AddAccountPreference(services);
        return services.BuildServiceProvider();
    }

    private static void AddAccountPreference(IServiceCollection services)
    {
        AddProfileServices(services);
        services.AddSingleton<AuthenticationStateProvider, PreferenceAuthenticationStateProvider>();
    }

    private static void AddProfileServices(IServiceCollection services)
    {
        services.AddSingleton<IUserProfileProvider, BrowserOfflinePreferenceTests.MemoryProfiles>();
        services.AddSingleton(new UserProfileStoreOptions { InstanceId = "instance-a" });
        services.AddScoped<UserProfileService>();
        services.AddScoped<BrowserAccountProfile>();
        services.AddSingleton<IPreferenceMigrationStorage, BrowserOfflinePreferenceTests.MigrationStorage>();
    }

    // @spec UX-027 UX-029 UX-030 UX-031 UX-033
    [Fact]
    public async Task PersonalSites_ManagedFromEmptyCatalogAndKeepInputOnFailure()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        await using var renderer = new CategoryRenderer(provider);
        var profiles = provider.GetRequiredService<UserProfileService>();
        var store = (BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>();
        var alice = BrowserOfflinePreferenceTests.Alice;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing([], SiteViewMode.AllSites);
            await renderer.Press("Manage my sites");
            Assert.Contains("You have no personal sites.", renderer.Text());
            await renderer.Press("Add site");
            await renderer.Press("Save site");
            Assert.Contains("Name is required.", renderer.Text());
            Assert.Contains("Enter an absolute http or https URL", renderer.Text());
            Assert.Empty((await profiles.GetAsync(alice)).Profile.GetProperty("sites").EnumerateObject());

            await renderer.Fill("personal-site-name", "Notes");
            await renderer.Fill("personal-site-url", "https://notes.example/");
            await renderer.Fill("personal-site-categories", "Docs, Work");
            await renderer.Press("Save site");
            var site = Assert.Single((await profiles.GetAsync(alice)).Profile.GetProperty("sites").EnumerateObject());
            Assert.Equal("Notes", site.Value.GetProperty("name").GetString());
            Assert.Contains("Notes", renderer.Text());
            Assert.DoesNotContain("Save site", renderer.Text());

            await renderer.Press("Edit");
            Assert.Equal("Notes", renderer.InputValue("personal-site-name"));
            await renderer.Fill("personal-site-name", "Journal");
            store.Unavailable = true;
            await renderer.Press("Save site");
            Assert.Contains("unavailable", renderer.Text());
            Assert.Equal("Journal", renderer.InputValue("personal-site-name"));
            store.Unavailable = false;
            Assert.Equal("Notes", (await profiles.GetAsync(alice)).Profile.GetProperty("sites").GetProperty(site.Name).GetProperty("name").GetString());

            await renderer.RefreshPreference();
            Assert.Equal("Journal", renderer.InputValue("personal-site-name"));
            await renderer.Press("Cancel");
            await renderer.Press("Remove");
            Assert.NotEmpty((await profiles.GetAsync(alice)).Profile.GetProperty("sites").EnumerateObject());
            await renderer.Press("Confirm remove");
            Assert.Empty((await profiles.GetAsync(alice)).Profile.GetProperty("sites").EnumerateObject());

            await renderer.Press("Add site");
            await renderer.Fill("personal-site-name", "Alice draft");
            var authentication = (PreferenceAuthenticationStateProvider)provider.GetRequiredService<AuthenticationStateProvider>();
            authentication.SwitchTo("bob");
            Assert.False(renderer.HasInput("personal-site-name"));
            Assert.DoesNotContain("Alice draft", renderer.Text());
        });
    }

    // @spec UX-027
    [Fact]
    public async Task PersonalSites_ProfileFailureKeepsManagedCatalog()
    {
        await using var provider = BrowsingServices(new PreferenceStorage());
        ((BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>()).Unavailable = true;
        await using var renderer = new CategoryRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowSearch([new SiteInfo { Id = "photos", Name = "Photos", Categories = ["Media"] }]);
            Assert.Contains("Media", renderer.Text());
            Assert.Contains("Account profile unavailable", renderer.Text());
            await renderer.Press("Manage my sites");
            Assert.Contains("Personal sites are unavailable", renderer.Text());
            Assert.False(renderer.HasButton("Add site"));
        });
    }

    // @spec UX-025 UX-032
    [Fact]
    public async Task PersonalSites_SourceQualifiedIdentityKeepsCollisionsAndClicksSeparate()
    {
        var storage = new PreferenceStorage();
        await using var provider = BrowsingServices(storage);
        var id = Guid.NewGuid().ToString("D");
        var tracker = provider.GetRequiredService<ISiteClickTracker>();
        await tracker.RecordClickAsync(id);
        SiteInfo[] sites =
        [
            new() { Id = id, Name = "Managed", Url = "https://same.example/", Categories = ["Tools"] },
            new PersonalSiteInfo { Id = id, Name = "Alpha", Url = "https://same.example/", Categories = ["tools"] }
        ];
        await using var renderer = new CategoryRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ShowBrowsing(sites, SiteViewMode.AllSites);
            Assert.Equal(["Alpha", "Managed"], renderer.SiteNames());
            Assert.Contains("Personal", renderer.Text());
            Assert.Equal([null, id], renderer.LauncherSiteIds());
        });
        await using var frequency = new CategoryRenderer(provider);
        await frequency.Dispatcher.InvokeAsync(async () =>
        {
            await frequency.ShowBrowsing(sites, SiteViewMode.Frequency);
            Assert.Contains("Most Used Sites", frequency.Text());
            Assert.Equal(["Managed", "Alpha"], frequency.SiteNames());
            await frequency.ShowBrowsing(sites, SiteViewMode.Categories);
            Assert.Contains("Tools", frequency.Text());
            Assert.Contains("tools", frequency.Text());
        });
    }

    // @spec UX-018 UX-020 UX-027 UX-032
    [Fact]
    public async Task SiteProvider_ComposesPersonalSitesIndependentlyOfManagedCatalog()
    {
        var digitalFortress = new LiveProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<IDigitalFortressProvider>(digitalFortress);
        services.AddSingleton<IClientBrowserSession, TestBrowserSession>();
        AddAccountPreference(services);
        await using var provider = services.BuildServiceProvider();
        var profiles = provider.GetRequiredService<UserProfileService>();
        var alice = BrowserOfflinePreferenceTests.Alice;
        var created = await profiles.CreateSiteAsync(alice, (await profiles.GetAsync(alice)).ETag,
            JsonSerializer.SerializeToElement(new { name = "Diary", url = "https://photos.example/" }));
        var id = created.Site.GetProperty("id").GetString()!;
        await using var renderer = new SiteProviderRenderer(provider);

        await renderer.Dispatcher.InvokeAsync(renderer.Show);
        await renderer.WaitFor(() => renderer.Text().Contains("Photos,Diary"));

        digitalFortress.Update(new SiteInfo { Id = id, Name = "Twin", Url = "https://photos.example/" });
        await renderer.WaitFor(() => renderer.Text().Contains("Twin,Diary"));
        Assert.DoesNotContain((await digitalFortress.GetSiteDetailsAsync()).Sites, site => site.Name == "Diary");

        digitalFortress.Fail();
        await renderer.WaitFor(() => renderer.State() == "unavailable" && renderer.Text().Contains("Diary"));
        Assert.DoesNotContain("Twin", renderer.Text());

        digitalFortress.Update(new SiteInfo { Id = "photos", Name = "Photos" });
        await renderer.WaitFor(() => renderer.State() is null && renderer.Text().Contains("Photos,Diary"));
    }

    // @spec UX-027
    [Fact]
    public async Task SiteProvider_ProfileFailureKeepsManagedCatalog()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton<IJSRuntime, NoJavaScriptRuntime>();
        services.AddSingleton<IDigitalFortressProvider>(new LiveProvider());
        services.AddSingleton<IClientBrowserSession, TestBrowserSession>();
        AddAccountPreference(services);
        await using var provider = services.BuildServiceProvider();
        ((BrowserOfflinePreferenceTests.MemoryProfiles)provider.GetRequiredService<IUserProfileProvider>()).Unavailable = true;
        await using var renderer = new SiteProviderRenderer(provider);

        await renderer.Dispatcher.InvokeAsync(renderer.Show);
        await renderer.WaitFor(() => renderer.State() is null && renderer.Text().Contains("Photos"));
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
        AddProfileServices(services);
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

        public Task RefreshPreference() => Press("Refresh preference");

        private IEnumerable<FluentButton> Buttons(string text) => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component && frame.Component is FluentButton button
                && button.ChildContent is not null
                && Frames(frame.ComponentId).Any(child => child.FrameType == RenderTreeFrameType.Text
                    && child.TextContent.Trim() == text))
            .Select(frame => (FluentButton)frame.Component);

        public bool HasButton(string text) => Buttons(text).Any();

        public Task Press(string text) => Buttons(text).Single().OnClick.InvokeAsync();

        private RenderTreeFrame[] InputAttributes(string id)
        {
            var frames = Frames(rootId!.Value).ToArray();
            for (var i = 0; i < frames.Length; i++)
            {
                if (frames[i].FrameType != RenderTreeFrameType.Element || frames[i].ElementName is not ("input" or "textarea"))
                    continue;
                var attributes = frames.Skip(i + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray();
                if (attributes.Any(frame => frame.AttributeName == "id" && Equals(frame.AttributeValue, id)))
                    return attributes;
            }
            return [];
        }

        public bool HasInput(string id) => InputAttributes(id).Length > 0;

        public string? InputValue(string id) =>
            InputAttributes(id).FirstOrDefault(frame => frame.AttributeName == "value").AttributeValue as string;

        public Task Fill(string id, string value)
        {
            var handler = InputAttributes(id).Single(frame => frame.AttributeName == "onchange").AttributeEventHandlerId;
            return DispatchEventAsync(handler, null, new ChangeEventArgs { Value = value });
        }

        public string?[] LauncherSiteIds() => Frames(rootId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component && frame.Component is SiteLauncher)
            .Select(frame => ((SiteLauncher)frame.Component).SiteId)
            .ToArray();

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
