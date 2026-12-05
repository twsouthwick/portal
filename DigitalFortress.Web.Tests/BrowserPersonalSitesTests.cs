using DigitalFortress.Core;
using DigitalFortress.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static DigitalFortress.Web.Tests.BrowserOfflinePreferenceTests;

namespace DigitalFortress.Web.Tests;

public sealed class BrowserPersonalSitesTests
{
    // @spec UX-025 UX-027 UX-029 SITE-040 SITE-043
    [Fact]
    public async Task CreateEditAndDeleteWriteThroughTheProfileAndReloadForTheSameAccount()
    {
        var store = new MemoryProfiles();
        var hub = new BrowserProfileSnapshots();
        var model = Sites(store, hub);
        await model.RefreshAsync(Alice);
        Assert.True(model.IsLoaded);
        Assert.Empty(model.Sites);

        await Add(model, "Notes", "https://notes.example/", categories: "Work, Home");
        await Add(model, "Notes mirror", "https://notes.example/");
        Assert.Equal(2, model.Sites.Count);
        Assert.All(model.Sites, site => Assert.Equal(SiteSource.Personal, site.Source));
        Assert.Equal(2, model.Sites.Select(site => site.Id).Distinct().Count());
        var notes = model.Sites.Single(site => site.Name == "Notes");
        Assert.True(Guid.TryParse(notes.Id, out _));
        Assert.Equal(["Work", "Home"], notes.Categories);
        Assert.Equal("bi bi-globe", notes.Icon);
        Assert.True(notes.IsAvailable);
        Assert.Empty(notes.Roles);
        Assert.Empty(notes.Apps);
        Assert.Null(notes.Content);
        Assert.Null(model.Draft);

        model.BeginEdit(notes.Id);
        Assert.Equal("Work, Home", model.Draft!.Categories);
        model.Draft.Name = "Team notes";
        model.Draft.Icon = "bi bi-journal";
        model.Draft.Categories = string.Empty;
        Assert.True(await model.SaveAsync());
        var edited = model.Sites.Single(site => site.Id == notes.Id);
        Assert.Equal("Team notes", edited.Name);
        Assert.Equal("bi bi-journal", edited.Icon);
        Assert.Empty(edited.Categories);

        var reloaded = Sites(store, new BrowserProfileSnapshots());
        await reloaded.RefreshAsync(Alice);
        Assert.Equal(model.Sites.Select(site => (site.Id, site.Name)), reloaded.Sites.Select(site => (site.Id, site.Name)));

        model.RequestDelete(notes.Id);
        Assert.Equal(notes.Id, model.PendingDeleteId);
        Assert.True(await model.DeleteAsync());
        Assert.Equal(["Notes mirror"], model.Sites.Select(site => site.Name));

        var bob = Sites(store, new BrowserProfileSnapshots());
        await bob.RefreshAsync(UserProfileEndpointTests.Principal("bob"));
        Assert.True(bob.IsLoaded);
        Assert.Empty(bob.Sites);
    }

    // @spec UX-025
    [Theory]
    [InlineData("", "https://ok.example/", "", "", nameof(PersonalSiteDraft.Name))]
    [InlineData("Name", "notes.example", "", "", nameof(PersonalSiteDraft.Url))]
    [InlineData("Name", "ftp://notes.example/", "", "", nameof(PersonalSiteDraft.Url))]
    [InlineData("Name", "https://user:secret@notes.example/", "", "", nameof(PersonalSiteDraft.Url))]
    [InlineData("Name", "https://ok.example/", "fa fa-star", "", nameof(PersonalSiteDraft.Icon))]
    [InlineData("Name", "https://ok.example/", "", "a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q,r,s,t,u", nameof(PersonalSiteDraft.Categories))]
    public async Task ClientValidationKeepsTheDraftAndDoesNotWrite(string name, string url, string icon, string categories, string field)
    {
        var store = new MemoryProfiles();
        var model = Sites(store, new BrowserProfileSnapshots());
        await model.RefreshAsync(Alice);
        model.BeginAdd();
        model.Draft!.Name = name;
        model.Draft.Url = url;
        model.Draft.Icon = icon;
        model.Draft.Categories = categories;
        Assert.False(await model.SaveAsync());
        Assert.Contains(field, model.FieldErrors.Keys);
        Assert.NotNull(model.Draft);
        Assert.Equal(0, store.Writes);
    }

    // @spec UX-027 UX-029
    [Fact]
    public async Task UnavailableStorageIsReportedAndFailedSavesKeepTheDraft()
    {
        var store = new MemoryProfiles();
        var model = Sites(store, new BrowserProfileSnapshots());
        store.Unavailable = true;
        await model.RefreshAsync(Alice);
        Assert.False(model.IsLoaded);
        Assert.NotNull(model.Error);

        store.Unavailable = false;
        await model.RefreshAsync(Alice);
        model.BeginAdd();
        model.Draft!.Name = "Notes";
        model.Draft.Url = "https://notes.example/";
        store.FailBeforeCommit = true;
        Assert.False(await model.SaveAsync());
        Assert.NotNull(model.Error);
        Assert.Equal("Notes", model.Draft!.Name);
        Assert.Empty(model.Sites);

        store.FailBeforeCommit = false;
        Assert.True(await model.SaveAsync());
        Assert.Single(model.Sites);
        Assert.Null(model.Error);
    }

    // @spec UX-029
    [Fact]
    public async Task StaleWritesRefreshAndRequireAnExplicitSave()
    {
        var store = new MemoryProfiles();
        var first = Sites(store, new BrowserProfileSnapshots());
        var second = Sites(store, new BrowserProfileSnapshots());
        await first.RefreshAsync(Alice);
        await second.RefreshAsync(Alice);
        await Add(first, "Winner", "https://winner.example/");

        second.BeginAdd();
        second.Draft!.Name = "Late";
        second.Draft.Url = "https://late.example/";
        Assert.False(await second.SaveAsync());
        Assert.NotNull(second.Error);
        Assert.Equal("Late", second.Draft!.Name);
        Assert.Equal(["Winner"], second.Sites.Select(site => site.Name));

        Assert.True(await second.SaveAsync());
        Assert.Equal(["Late", "Winner"], second.Sites.Select(site => site.Name));
    }

    // @spec UX-029
    [Fact]
    public async Task EditingASiteDeletedElsewhereRefreshesWithoutRecreatingIt()
    {
        var store = new MemoryProfiles();
        var first = Sites(store, new BrowserProfileSnapshots());
        var second = Sites(store, new BrowserProfileSnapshots());
        await first.RefreshAsync(Alice);
        await Add(first, "Notes", "https://notes.example/");
        await second.RefreshAsync(Alice);
        var id = first.Sites.Single().Id;
        first.RequestDelete(id);
        Assert.True(await first.DeleteAsync());

        second.BeginEdit(id);
        second.Draft!.Name = "Renamed";
        Assert.False(await second.SaveAsync());
        Assert.NotNull(second.Error);
        Assert.Empty(second.Sites);
        Assert.Equal("Renamed", second.Draft!.Name);
        Assert.Empty(store.Records.Values.Single().Profile.GetProperty("sites").EnumerateObject());
    }

    // @spec UX-028 UX-029
    [Fact]
    public async Task ProfileModelsInOneCircuitShareTheLatestEtag()
    {
        var store = new MemoryProfiles();
        var hub = new BrowserProfileSnapshots();
        var service = Service(store);
        var preference = new BrowserOfflinePreference(service, new MigrationStorage(),
            NullLogger<BrowserOfflinePreference>.Instance, hub);
        var sites = new BrowserPersonalSites(service, hub, NullLogger<BrowserPersonalSites>.Instance);
        await preference.RefreshAsync(Alice);
        await sites.RefreshAsync(Alice);

        await preference.SaveAsync(true);
        Assert.Null(preference.Error);
        await Add(sites, "Notes", "https://notes.example/");
        await preference.SaveAsync(false);
        Assert.Null(preference.Error);
        Assert.False(preference.IsUnsaved);
        await Add(sites, "Docs", "https://docs.example/");
        Assert.Equal(2, sites.Sites.Count);
    }

    // @spec UX-033
    [Fact]
    public async Task RemoteSnapshotKeepsDraftAndOriginalValidatorUntilConflictIsReported()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var model = Sites(store, snapshots);
        var service = Service(store);
        await model.RefreshAsync(Alice);
        await Add(model, "Notes", "https://notes.example/");
        var id = model.Sites.Single().Id;
        model.BeginEdit(id);
        model.Draft!.Name = "My draft";

        var before = await service.GetAsync(Alice);
        var changed = await service.PatchAsync(Alice, before.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                sites = new Dictionary<string, object> { [id] = new { name = "Remote edit" } }
            }));
        snapshots.Publish(new object(), Alice, changed);
        Assert.Equal("Remote edit", model.Sites.Single().Name);
        Assert.Equal("My draft", model.Draft.Name);

        Assert.False(await model.SaveAsync());
        Assert.Contains("changed", model.Error);
        Assert.Equal("My draft", model.Draft.Name);
        Assert.Equal("Remote edit", (await service.GetAsync(Alice)).Profile
            .GetProperty("sites").GetProperty(id).GetProperty("name").GetString());
        Assert.True(await model.SaveAsync());
        Assert.Equal("My draft", model.Sites.Single().Name);
    }

    // @spec UX-033 UX-035
    [Fact]
    public async Task NotificationRecoveryClearsAConflictRefreshFailureButKeepsTheDraft()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        using var model = Sites(store, snapshots);
        await model.RefreshAsync(Alice);
        await Add(model, "Notes", "https://notes.example/");
        var id = model.Sites.Single().Id;
        model.BeginEdit(id);
        model.Draft!.Name = "My draft";
        var before = await service.GetAsync(Alice);
        await service.PatchAsync(Alice, before.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                sites = new Dictionary<string, object> { [id] = new { name = "Remote edit" } }
            }));

        store.AfterNextRead = () => store.Unavailable = true;
        Assert.False(await model.SaveAsync());
        Assert.Contains("unavailable", model.Error);
        store.Unavailable = false;
        snapshots.Publish(new object(), Alice, await service.GetAsync(Alice));
        Assert.Null(model.Error);
        Assert.Equal("My draft", model.Draft!.Name);
        Assert.Equal("Remote edit", model.Sites.Single().Name);
    }

    // @spec UX-031 UX-034
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayedSuccessfulWriteDoesNotReplaceANewerAcceptedProfile(bool savePreference)
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        using var preference = new BrowserOfflinePreference(service, new MigrationStorage(),
            NullLogger<BrowserOfflinePreference>.Instance, snapshots);
        using var sites = new BrowserPersonalSites(service, snapshots, NullLogger<BrowserPersonalSites>.Instance);
        await preference.RefreshAsync(Alice);
        await sites.RefreshAsync(Alice);
        if (!savePreference)
        {
            sites.BeginAdd();
            sites.Draft!.Name = "Local site";
            sites.Draft.Url = "https://local.example/";
        }

        store.PauseNextWriteAfterCommit();
        var saving = savePreference ? preference.SaveAsync(true) : sites.SaveAsync();
        await store.WriteCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var current = await service.GetAsync(Alice);
            var newer = savePreference
                ? (await service.CreateSiteAsync(Alice, current.ETag,
                    System.Text.Json.JsonSerializer.SerializeToElement(new
                    {
                        name = "Remote site", url = "https://remote.example/"
                    }))).Snapshot
                : await service.PatchAsync(Alice, current.ETag, Patch(true));
            snapshots.Publish(new object(), Alice, newer);
        }
        finally
        {
            store.ReleaseWrite();
        }
        await saving;

        Assert.True(preference.Value);
        Assert.Equal([savePreference ? "Remote site" : "Local site"], sites.Sites.Select(site => site.Name));
        await preference.SaveAsync(false);
        Assert.False(preference.IsUnsaved);
    }

    // @spec UX-033 UX-034
    [Fact]
    public async Task ADelayedDeleteReconcilesAnotherSiteRemovedDuringAnEdit()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        using var sites = Sites(store, snapshots);
        await sites.RefreshAsync(Alice);
        await Add(sites, "First", "https://first.example/");
        await Add(sites, "Second", "https://second.example/");
        var first = sites.Sites.Single(site => site.Name == "First").Id;
        var second = sites.Sites.Single(site => site.Name == "Second").Id;
        sites.BeginEdit(second);
        sites.Draft!.Name = "My draft";
        sites.RequestDelete(first);

        store.PauseNextWriteAfterCommit();
        var deleting = sites.DeleteAsync();
        await store.WriteCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var current = await service.GetAsync(Alice);
            var newer = await service.PatchAsync(Alice, current.ETag,
                System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    sites = new Dictionary<string, object?> { [second] = null }
                }));
            snapshots.Publish(new object(), Alice, newer);
        }
        finally
        {
            store.ReleaseWrite();
        }
        Assert.True(await deleting);

        Assert.Empty(sites.Sites);
        Assert.Null(sites.EditingId);
        Assert.Equal("My draft", sites.Draft!.Name);
        Assert.Contains("removed", sites.Error);
    }

    // @spec UX-024 UX-031 UX-034
    [Fact]
    public async Task ADelayedMigrationDoesNotReplaceANewerAcceptedProfile()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        using var preference = new BrowserOfflinePreference(service, new MigrationStorage { Legacy = true },
            NullLogger<BrowserOfflinePreference>.Instance, snapshots);
        using var sites = new BrowserPersonalSites(service, snapshots, NullLogger<BrowserPersonalSites>.Instance);
        await sites.RefreshAsync(Alice);

        store.PauseNextWriteAfterCommit();
        var migration = preference.RefreshAsync(Alice);
        await store.WriteCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var current = await service.GetAsync(Alice);
            var newer = await service.CreateSiteAsync(Alice, current.ETag,
                System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    name = "Remote site", url = "https://remote.example/"
                }));
            snapshots.Publish(new object(), Alice, newer.Snapshot);
        }
        finally
        {
            store.ReleaseWrite();
        }
        await migration;

        Assert.True(preference.Value);
        Assert.Equal(["Remote site"], sites.Sites.Select(site => site.Name));
    }

    // @spec UX-031 UX-035
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommittedWriteReportsAnUnsuccessfulRevalidationWithoutRetainingAnUnsavedDraft(bool savePreference)
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        using var preference = new BrowserOfflinePreference(service, new MigrationStorage(),
            NullLogger<BrowserOfflinePreference>.Instance, snapshots);
        using var sites = new BrowserPersonalSites(service, snapshots, NullLogger<BrowserPersonalSites>.Instance);
        await preference.RefreshAsync(Alice);
        await sites.RefreshAsync(Alice);
        if (!savePreference)
        {
            sites.BeginAdd();
            sites.Draft!.Name = "Saved site";
            sites.Draft.Url = "https://saved.example/";
        }

        store.PauseNextWriteAfterCommit();
        var saving = savePreference ? preference.SaveAsync(true) : sites.SaveAsync();
        await store.WriteCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            snapshots.Publish(new object(), Alice, await service.GetAsync(Alice));
            store.Unavailable = true;
        }
        finally
        {
            store.ReleaseWrite();
        }
        await saving;

        Assert.False(preference.IsLoaded);
        Assert.False(sites.IsLoaded);
        Assert.False(preference.IsUnsaved);
        Assert.Null(sites.Draft);
        Assert.Contains("saved, but", savePreference ? preference.Error : sites.Error);
        store.Unavailable = false;
        await sites.RefreshAsync(Alice);
        await preference.RefreshAsync(Alice);
        Assert.Equal(savePreference, preference.Value);
        Assert.Equal(savePreference ? [] : ["Saved site"], sites.Sites.Select(site => site.Name));
    }

    // @spec UX-024 UX-031 UX-035
    [Fact]
    public async Task ACommittedMigrationRetainsItsJournalWhenRevalidationFails()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var service = Service(store);
        var storage = new MigrationStorage { Legacy = true };
        using var preference = new BrowserOfflinePreference(service, storage,
            NullLogger<BrowserOfflinePreference>.Instance, snapshots);
        using var sites = new BrowserPersonalSites(service, snapshots, NullLogger<BrowserPersonalSites>.Instance);
        await sites.RefreshAsync(Alice);

        store.PauseNextWriteAfterCommit();
        var migration = preference.RefreshAsync(Alice);
        await store.WriteCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            snapshots.Publish(new object(), Alice, await service.GetAsync(Alice));
            store.Unavailable = true;
        }
        finally
        {
            store.ReleaseWrite();
        }
        await migration;

        Assert.False(preference.IsLoaded);
        Assert.False(sites.IsLoaded);
        Assert.NotNull(preference.MigrationError);
        Assert.False(storage.Completed);
        Assert.True(storage.Legacy);
        store.Unavailable = false;
        await preference.RefreshAsync(Alice);
        Assert.True(preference.IsLoaded);
        Assert.True(preference.Value);
        Assert.True(storage.Completed);
        Assert.Equal(1, store.Writes);
    }

    // @spec UX-033
    [Fact]
    public async Task RemoteRemovalKeepsEditButClosesDeleteConfirmation()
    {
        var store = new MemoryProfiles();
        var snapshots = new BrowserProfileSnapshots();
        var model = Sites(store, snapshots);
        var service = Service(store);
        await model.RefreshAsync(Alice);
        await Add(model, "Notes", "https://notes.example/");
        var id = model.Sites.Single().Id;
        model.BeginEdit(id);
        model.Draft!.Name = "My draft";
        model.RequestDelete(id);

        var before = await service.GetAsync(Alice);
        var removed = await service.PatchAsync(Alice, before.ETag,
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                sites = new Dictionary<string, object?> { [id] = null }
            }));
        snapshots.Publish(new object(), Alice, removed);
        Assert.Empty(model.Sites);
        Assert.Null(model.PendingDeleteId);
        Assert.Equal("My draft", model.Draft.Name);
        Assert.Contains("removed", model.Error);
        Assert.False(await model.SaveAsync());
        Assert.True(await model.SaveAsync());
        Assert.Equal("My draft", model.Sites.Single().Name);
    }

    // @spec UX-032
    [Fact]
    public async Task AnotherInstanceAndAReadFromARetiredScopeCannotReplaceTheActiveProfile()
    {
        var firstStore = new MemoryProfiles("instance-a");
        var secondStore = new MemoryProfiles("instance-b");
        var snapshots = new BrowserProfileSnapshots();
        using var first = new BrowserPersonalSites(Service(firstStore, "instance-a"), snapshots,
            NullLogger<BrowserPersonalSites>.Instance);
        using var second = new BrowserPersonalSites(Service(secondStore, "instance-b"), snapshots,
            NullLogger<BrowserPersonalSites>.Instance);
        await first.RefreshAsync(Alice);
        await Add(first, "First instance", "https://first.example/");
        await second.RefreshAsync(Alice);
        await Add(second, "Second instance", "https://second.example/");

        firstStore.PauseNextRead();
        var late = first.RefreshAsync(Alice);
        await firstStore.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        first.Clear();
        var old = await Service(firstStore, "instance-a").GetAsync(Alice);
        snapshots.Publish(new object(), Alice, old);
        firstStore.ReleaseRead();
        await late;
        Assert.False(first.IsLoaded);
        Assert.Equal(["Second instance"], second.Sites.Select(site => site.Name));

        second.Clear();
        secondStore.Unavailable = true;
        await second.RefreshAsync(Alice);
        Assert.False(second.IsLoaded);
        snapshots.Publish(new object(), Alice, old);
        Assert.False(second.IsLoaded);
        Assert.Empty(second.Sites);
    }

    // @spec UX-029
    [Fact]
    public async Task ClearingDiscardsSitesDraftsErrorsAndLateResults()
    {
        var store = new MemoryProfiles();
        var model = Sites(store, new BrowserProfileSnapshots());
        await model.RefreshAsync(Alice);
        await Add(model, "Notes", "https://notes.example/");
        model.BeginAdd();
        var gate = new TaskCompletionSource();
        store.ReadGate = gate.Task;
        var late = model.RefreshAsync(Alice);
        model.Clear();
        Assert.False(model.IsLoaded);
        Assert.Empty(model.Sites);
        Assert.Null(model.Draft);
        Assert.Null(model.Error);
        gate.SetResult();
        await late;
        Assert.False(model.IsLoaded);
        Assert.Empty(model.Sites);
    }

    // @spec UX-028 UX-029
    [Fact]
    public async Task SharedEtagIsNotAdoptedOverAnOpenDraftWhoseSiteChangedElsewhere()
    {
        var store = new MemoryProfiles();
        var hub = new BrowserProfileSnapshots();
        var service = Service(store);
        var preference = new BrowserOfflinePreference(service, new MigrationStorage(),
            NullLogger<BrowserOfflinePreference>.Instance, hub);
        var sites = new BrowserPersonalSites(service, hub, NullLogger<BrowserPersonalSites>.Instance);
        var other = Sites(store, new BrowserProfileSnapshots());
        await preference.RefreshAsync(Alice);
        await sites.RefreshAsync(Alice);
        await Add(sites, "Notes", "https://notes.example/");
        await other.RefreshAsync(Alice);
        await preference.RefreshAsync(Alice);
        var id = sites.Sites.Single().Id;

        sites.BeginEdit(id);
        sites.Draft!.Description = "Mine";
        other.BeginEdit(id);
        other.Draft!.Name = "Theirs";
        Assert.True(await other.SaveAsync());
        await preference.RefreshAsync(Alice);
        await preference.SaveAsync(true);
        Assert.Null(preference.Error);

        Assert.False(await sites.SaveAsync());
        Assert.NotNull(sites.Error);
        Assert.Equal("Mine", sites.Draft!.Description);
        var stored = store.Records.Values.Single().Profile.GetProperty("sites").GetProperty(id);
        Assert.Equal("Theirs", stored.GetProperty("name").GetString());
    }

    // @spec SITE-040
    [Fact]
    public async Task CategoriesContainingCommasSurviveProjectionAndUnrelatedEdits()
    {
        var store = new MemoryProfiles();
        var service = Service(store);
        var model = Sites(store, new BrowserProfileSnapshots());
        var snapshot = await service.GetAsync(Alice);
        await service.CreateSiteAsync(Alice, snapshot.ETag, System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            name = "Lab",
            url = "https://lab.example/",
            categories = new[] { "Research, Development", "Home" }
        }));
        await model.RefreshAsync(Alice);
        var lab = model.Sites.Single();
        Assert.Equal(["Research, Development", "Home"], lab.Categories);

        model.BeginEdit(lab.Id);
        model.Draft!.Name = "Lab notes";
        Assert.True(await model.SaveAsync(), model.Error);
        Assert.Equal(["Research, Development", "Home"], model.Sites.Single().Categories);
    }

    internal static BrowserPersonalSites Sites(MemoryProfiles store, BrowserProfileSnapshots hub) =>
        new(Service(store), hub, NullLogger<BrowserPersonalSites>.Instance);

    internal static async Task Add(BrowserPersonalSites model, string name, string url, string categories = "")
    {
        model.BeginAdd();
        model.Draft!.Name = name;
        model.Draft.Url = url;
        model.Draft.Categories = categories;
        Assert.True(await model.SaveAsync(), model.Error);
    }
}
