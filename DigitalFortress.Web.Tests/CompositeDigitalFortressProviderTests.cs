using Microsoft.Extensions.Primitives;
using DigitalFortress.Web.Services;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class CompositeDigitalFortressProviderTests
{
    // @spec SITE-027
    [Fact]
    public async Task GetSiteDetails_CombinesProvidersAndPrefersFirstForDuplicateIds()
    {
        var files = new TestProvider(new DigitalFortressDetails("File Digital Fortress")
        {
            Description = "From files",
            HomeNetworkCidrs = ["192.0.2.0/24"],
            Sites = [new SiteInfo { Id = "home", Name = "File home", Roles = ["admin"] }]
        });
        var kubernetes = new TestProvider(new DigitalFortressDetails("Kubernetes")
        {
            Sites =
            [
                new SiteInfo { Id = "HOME", Name = "Kubernetes home" },
                new SiteInfo { Id = "other", Name = "Other" }
            ]
        });
        var provider = new CompositeDigitalFortressProvider(files, kubernetes);

        var result = await provider.GetSiteDetailsAsync();
        Assert.Equal("File Digital Fortress", result.Name);
        Assert.Equal("From files", result.Description);
        Assert.Equal(["192.0.2.0/24"], result.HomeNetworkCidrs);
        Assert.Collection(result.Sites,
            site =>
            {
                Assert.Equal("File home", site.Name);
                Assert.Equal(["admin"], site.Roles);
            },
            site => Assert.Equal("Other", site.Name));

        kubernetes.Details = new DigitalFortressDetails("Kubernetes")
        {
            Sites = [new SiteInfo { Id = "new", Name = "New" }]
        };
        Assert.Equal(["home", "new"], (await provider.GetSiteDetailsAsync()).Sites.Select(site => site.Id));
    }

    // @spec SITE-027
    [Fact]
    public async Task GetSiteDetails_DoesNotUseLaterHomeNetworksWhenFirstProviderOmitsThem()
    {
        var provider = new CompositeDigitalFortressProvider(
            new TestProvider(new DigitalFortressDetails("First")),
            new TestProvider(new DigitalFortressDetails("Second") { HomeNetworkCidrs = ["192.0.2.0/24"] }));

        Assert.Null((await provider.GetSiteDetailsAsync()).HomeNetworkCidrs);
    }

    [Fact]
    public async Task GetSiteDetails_PropagatesProviderErrors()
    {
        var provider = new CompositeDigitalFortressProvider(
            new TestProvider(new DigitalFortressDetails("File") { Sites = [new SiteInfo { Id = "home" }] }),
            new FailingProvider());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.GetSiteDetailsAsync());
    }

    // @spec SITE-034
    [Fact]
    public void GetChangeToken_SignalsWhenAnyChangingProviderChanges()
    {
        var first = new TestProvider(new DigitalFortressDetails("First"));
        var second = new TestProvider(new DigitalFortressDetails("Second"));
        var provider = new CompositeDigitalFortressProvider(first, new FailingProvider(), second);

        var token = provider.GetChangeToken();
        Assert.False(token.HasChanged);
        second.Signal();
        Assert.True(token.HasChanged);
        Assert.False(provider.GetChangeToken().HasChanged);

        Assert.False(new CompositeDigitalFortressProvider(new FailingProvider()).GetChangeToken().ActiveChangeCallbacks);
    }

    private sealed class TestProvider(DigitalFortressDetails details) : IDigitalFortressProvider
    {
        private CancellationTokenSource _changes = new();

        public DigitalFortressDetails Details { get; set; } = details;

        public IChangeToken GetChangeToken() => new CancellationChangeToken(_changes.Token);

        public void Signal() => Interlocked.Exchange(ref _changes, new CancellationTokenSource()).Cancel();
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Details);
    }

    private sealed class FailingProvider : IDigitalFortressProvider
    {
        public ValueTask<DigitalFortressDetails> GetSiteDetailsAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Kubernetes unavailable");
    }
}
