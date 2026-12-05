using Xunit;
using DigitalFortress.Web.Services;
using static DigitalFortress.Web.Tests.BrowserOfflinePreferenceTests;

namespace DigitalFortress.Web.Tests;

public sealed class BrowserPersonalSitesTests
{
    private static PersonalSiteDraft Draft(string name = "Notes", string url = "https://notes.example/",
        string description = "", string icon = "", string categories = "") =>
        new() { Name = name, Url = url, Description = description, Icon = icon, Categories = categories };

    // @spec UX-025 UX-029
    [Fact]
    public void DraftValidationReportsEachFieldWithoutFetchingUrls()
    {
        Assert.Empty(Draft(icon: "bi bi-journal", categories: "Docs, Work").Validate());
        var errors = Draft(name: " ", url: "ftp://files.example", description: new string('x', 2001),
            icon: "fa fa-x", categories: "Docs, docs").Validate();
        Assert.Equal(["Name", "Url", "Description", "Icon", "Categories"], errors.Keys);
        Assert.Contains("URL", Draft(url: "notes.example").Validate()["Url"]);
        Assert.True(Draft(url: "https://user:pass@notes.example/").Validate().ContainsKey("Url"));
        Assert.True(Draft(name: new string('n', 121)).Validate().ContainsKey("Name"));
        Assert.True(Draft(categories: string.Join(",", Enumerable.Range(0, 21))).Validate().ContainsKey("Categories"));
    }

    // @spec UX-025 UX-030 UX-032
    [Fact]
    public async Task CreateEditAndRemovePersistAndReloadInAnotherBrowser()
    {
        var store = new MemoryProfiles();
        var model = Model(store, new MigrationStorage());
        await model.RefreshAsync(Alice);
        Assert.True(await model.CreateSiteAsync(Draft(description: "Shared", icon: "bi bi-journal", categories: "Docs, docs2")));
        Assert.True(await model.CreateSiteAsync(Draft(name: "Notes again")));
        Assert.Null(model.SiteError);
        var created = Assert.Single(model.PersonalSites, site => site.Name == "Notes");
        Assert.True(Guid.TryParse(created.Id, out _));
        Assert.Equal(2, model.PersonalSites.Count(site => site.Url == "https://notes.example/"));
        Assert.Equal(["Docs", "docs2"], created.Categories);
        Assert.Equal("bi bi-journal", created.Icon);
        Assert.True(created.IsAvailable);
        Assert.Empty(created.Roles);
        Assert.Empty(created.Apps);
        Assert.Equal(string.Empty, created.UsageInstructions);
        Assert.Equal("bi bi-globe", Assert.Single(model.PersonalSites, site => site.Name == "Notes again").Icon);

        Assert.True(await model.UpdateSiteAsync(created.Id, Draft(name: "Journal", url: "https://journal.example/")));
        var other = Model(store, new MigrationStorage());
        await other.RefreshAsync(Alice);
        var edited = Assert.Single(other.PersonalSites, site => site.Id == created.Id);
        Assert.Equal("Journal", edited.Name);
        Assert.Equal(string.Empty, edited.Description);
        Assert.Empty(edited.Categories);
        Assert.Equal("bi bi-globe", edited.Icon);

        Assert.True(await other.DeleteSiteAsync(created.Id));
        await model.RefreshAsync(Alice);
        Assert.DoesNotContain(model.PersonalSites, site => site.Id == created.Id);
        Assert.Single(model.PersonalSites);
    }

    // @spec UX-031
    [Fact]
    public async Task StaleWriteRefetchesWithoutApplyingDraftAndRequiresResubmission()
    {
        var store = new MemoryProfiles();
        var model = Model(store, new MigrationStorage());
        var other = Model(store, new MigrationStorage());
        await model.RefreshAsync(Alice);
        await other.RefreshAsync(Alice);
        Assert.True(await other.CreateSiteAsync(Draft(name: "Winner")));

        Assert.False(await model.CreateSiteAsync(Draft(name: "Draft")));
        Assert.Contains("another session", model.SiteError);
        Assert.Equal(["Winner"], model.PersonalSites.Select(site => site.Name));
        Assert.True(model.IsLoaded);

        Assert.True(await model.CreateSiteAsync(Draft(name: "Draft")));
        Assert.Null(model.SiteError);
        Assert.Equal(["Draft", "Winner"], model.PersonalSites.Select(site => site.Name).Order());
    }

    // @spec UX-027 UX-031
    [Fact]
    public async Task FailedWritesAreSpecificAndNeverAppearSaved()
    {
        var store = new MemoryProfiles();
        var model = Model(store, new MigrationStorage());
        await model.RefreshAsync(Alice);

        Assert.False(await model.CreateSiteAsync(Draft(url: "javascript:alert(1)")));
        Assert.StartsWith("Not saved:", model.SiteError);
        Assert.Empty(model.PersonalSites);

        Assert.False(await model.UpdateSiteAsync(Guid.NewGuid().ToString("D"), Draft()));
        Assert.Contains("no longer exists", model.SiteError);

        store.Unavailable = true;
        Assert.False(await model.CreateSiteAsync(Draft()));
        Assert.Contains("unavailable", model.SiteError);
        Assert.False(model.IsLoaded);
        Assert.Empty(store.Records.Values.SelectMany(record => record.Profile.GetProperty("sites").EnumerateObject()));

        var anonymous = Model(store, new MigrationStorage());
        store.Unavailable = false;
        await anonymous.RefreshAsync(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()));
        Assert.False(anonymous.IsLoaded);
        Assert.False(await anonymous.CreateSiteAsync(Draft()));
        Assert.Contains("unavailable", anonymous.SiteError);
    }

    // @spec UX-033
    [Fact]
    public async Task AccountChangeDiscardsLatePersonalSiteResults()
    {
        var store = new MemoryProfiles();
        var model = Model(store, new MigrationStorage());
        await model.RefreshAsync(Alice);
        Assert.True(await model.CreateSiteAsync(Draft(name: "Alice site")));
        var changes = 0;
        model.Changed += () => changes++;

        var gate = new TaskCompletionSource();
        store.ReadGate = gate.Task;
        var pending = model.CreateSiteAsync(Draft(name: "Late"));
        model.Clear();
        Assert.Empty(model.PersonalSites);
        Assert.True(changes > 0);
        store.ReadGate = null;
        gate.SetResult();
        Assert.False(await pending);
        Assert.Empty(model.PersonalSites);
        Assert.Null(model.SiteError);

        await model.RefreshAsync(UserProfileEndpointTests.Principal("bob"));
        Assert.Empty(model.PersonalSites);
    }
}
