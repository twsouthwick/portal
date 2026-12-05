using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DigitalFortress.Web.Browser;
using DigitalFortress.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace DigitalFortress.Web.Tests;

public sealed class BrowserOfflinePreferenceTests
{
    // @spec UX-007
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserInteropFailuresAreLoggedAndRethrown(bool failImport)
    {
        var failure = new JSException("Browser operation failed");
        var logging = new InteropLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logging));
        services.AddSingleton<IJSRuntime>(new FailingBrowserRuntime(failure, failImport));
        services.AddClientBrowserSession();
        var provider = services.BuildServiceProvider();
        var browser = provider.GetRequiredService<IClientBrowserSession>();

        try
        {
            var thrown = await Assert.ThrowsAsync<JSException>(() => browser.OpenUrlInNewTabAsync("https://site.test/"));
            Assert.Same(failure, thrown);
            Assert.Contains(logging.Exceptions, exception => ReferenceEquals(exception, failure));
        }
        finally
        {
            if (failImport)
                await Assert.ThrowsAsync<JSException>(() => provider.DisposeAsync().AsTask());
            else
                await provider.DisposeAsync();
        }
    }

    private sealed class FailingBrowserRuntime(JSException failure, bool failImport) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            failImport
                ? ValueTask.FromException<TValue>(failure)
                : ValueTask.FromResult((TValue)(object)new FailingBrowserModule(failure));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            failImport
                ? ValueTask.FromException<TValue>(failure)
                : ValueTask.FromResult((TValue)(object)new FailingBrowserModule(failure));
    }

    private sealed class FailingBrowserModule(JSException failure) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromException<TValue>(failure);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromException<TValue>(failure);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InteropLoggerProvider : ILoggerProvider
    {
        public List<Exception?> Exceptions { get; } = [];
        public ILogger CreateLogger(string categoryName) => new InteropLogger(Exceptions);
        public void Dispose() { }

        private sealed class InteropLogger(List<Exception?> exceptions) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => exceptions.Add(exception);
        }
    }

    // @spec UX-024 UX-028
    [Theory]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task LegacyBooleansMigrateButMissingDoesNot(bool? legacy, bool expected)
    {
        var store = new MemoryProfiles();
        var storage = new MigrationStorage { Legacy = legacy };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.True(model.IsLoaded);
        Assert.Equal(expected, model.Value);
        Assert.Null(model.Error);
        Assert.Null(model.MigrationError);
        Assert.Equal(legacy.HasValue, storage.Completed);
        Assert.Equal(legacy.HasValue, store.Records.Count > 0);
        await model.RefreshAsync(Alice);
        Assert.Equal(expected, model.Value);
        Assert.Equal(legacy.HasValue ? 1 : 0, store.Writes);
    }

    // @spec UX-024 UX-028
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitServerValueWinsAndResetDoesNotReimport(bool saved)
    {
        var store = new MemoryProfiles();
        var service = Service(store);
        var initial = await service.GetAsync(Alice);
        var snapshot = await service.PatchAsync(Alice, initial.ETag, Patch(saved));
        var storage = new MigrationStorage { Legacy = !saved };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.Equal(saved, model.Value);
        Assert.True(storage.Completed);
        snapshot = await service.GetAsync(Alice);
        await service.ResetAsync(Alice, snapshot.ETag);
        storage.Legacy = true;
        await model.RefreshAsync(Alice);
        Assert.False(model.Value);

        var freshBrowser = Model(store, new MigrationStorage { Legacy = true });
        await freshBrowser.RefreshAsync(Alice);
        Assert.False(freshBrowser.Value);
        Assert.False((await service.GetAsync(Alice)).Profile.GetProperty("settings").TryGetProperty("hideOfflineApps", out _));
    }

    // @spec UX-024
    [Theory]
    [InlineData("Legacy preference is invalid.")]
    [InlineData("Browser storage is unavailable.")]
    public async Task FailedLegacyReadDoesNotCompleteOrApplyLocalValue(string error)
    {
        var store = new MemoryProfiles();
        var storage = new MigrationStorage { Legacy = true, Failure = error };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.True(model.IsLoaded);
        Assert.False(model.Value);
        Assert.Contains(error, model.MigrationError);
        Assert.False(storage.Completed);
        Assert.Null(storage.Pending);
        Assert.Empty(store.Records);
        storage.Failure = null;
        await model.RefreshAsync(Alice);
        Assert.True(model.Value);
    }

    // @spec UX-024
    [Fact]
    public async Task UncertainCommittedMigrationRetriesOriginalIdAndCleanupFailureIsVisible()
    {
        var store = new MemoryProfiles { FailAfterCommit = true };
        var storage = new MigrationStorage { Legacy = true };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        var id = storage.Pending!.Id;
        Assert.False(model.Value);
        Assert.NotNull(model.MigrationError);
        Assert.True(storage.Legacy);
        storage.CleanupFailure = true;
        await model.RefreshAsync(Alice);
        Assert.True(model.Value);
        Assert.Equal(id, storage.Pending.Id);
        Assert.NotNull(model.MigrationError);
        Assert.Equal(1, store.Writes);
        storage.CleanupFailure = false;
        await model.RefreshAsync(Alice);
        Assert.Null(model.MigrationError);
        Assert.True(storage.Completed);
        Assert.Null(storage.Legacy);
    }

    // @spec UX-024 UX-028
    [Fact]
    public async Task ConcurrentMigrationRefetchesWinnerAndStaleSaveRequiresExplicitRetry()
    {
        var store = new MemoryProfiles();
        var storage = new MigrationStorage { Legacy = true };
        var service = Service(store);
        storage.BeforeClaim = async () =>
        {
            var snapshot = await service.GetAsync(Alice);
            await service.PatchAsync(Alice, snapshot.ETag, Patch(false));
        };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.False(model.Value);
        Assert.True(storage.Completed);
        var other = Model(store, new MigrationStorage());
        await other.RefreshAsync(Alice);
        await other.SaveAsync(true);
        await model.SaveAsync(false);
        Assert.False(model.Value);
        Assert.True(model.IsUnsaved);
        Assert.Contains("changed", model.Error);
        Assert.True((await service.GetAsync(Alice)).Profile.GetProperty("settings").GetProperty("hideOfflineApps").GetBoolean());
        await model.SaveAsync(false);
        Assert.False(model.IsUnsaved);
        await other.RefreshAsync(Alice);
        Assert.False(other.Value);
    }

    // @spec UX-028
    [Fact]
    public async Task UnavailableLoadAndSaveAreNotSuccessAndRefreshDiscardsDraft()
    {
        var store = new MemoryProfiles { Unavailable = true };
        var model = Model(store, new MigrationStorage());
        await model.RefreshAsync(Alice);
        Assert.False(model.IsLoaded);
        Assert.NotNull(model.Error);
        store.Unavailable = false;
        await model.RefreshAsync(Alice);
        store.Unavailable = true;
        await model.SaveAsync(true);
        Assert.True(model.IsUnsaved);
        Assert.False(model.IsLoaded);
        Assert.True(model.Value);
        Assert.NotNull(model.Error);
        store.Unavailable = false;
        await model.RefreshAsync(Alice);
        Assert.False(model.Value);
        Assert.False(model.IsUnsaved);
    }

    // @spec UX-024 UX-028
    [Fact]
    public async Task AccountAndInstanceSwitchAbandonPendingMigrationAndDiscardLateResults()
    {
        var store = new MemoryProfiles { FailBeforeCommit = true };
        var storage = new MigrationStorage { Legacy = true };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.NotNull(storage.Pending);
        var bob = UserProfileEndpointTests.Principal("bob");
        await model.RefreshAsync(bob);
        Assert.False(model.Value);
        Assert.True(storage.Abandoned);
        Assert.True(storage.Legacy);
        Assert.Empty(store.Records);
        await model.RefreshAsync(Alice);
        Assert.False(model.Value);

        var instanceStorage = new MigrationStorage { Legacy = true };
        await Model(store, instanceStorage).RefreshAsync(Alice);
        await Model(store, instanceStorage, "instance-b").RefreshAsync(Alice);
        Assert.True(instanceStorage.Abandoned);
        Assert.Empty(store.Records);

        store.FailBeforeCommit = false;
        await model.SaveAsync(true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ReadGate = gate.Task;
        var loading = model.RefreshAsync(Alice);
        model.Clear();
        Assert.False(model.Value);
        Assert.False(model.IsLoaded);
        gate.SetResult();
        await loading;
        Assert.False(model.Value);
        Assert.False(model.IsLoaded);
        store.ReadGate = null;
        await model.RefreshAsync(bob);
        Assert.False(model.Value);
    }

    // @spec UX-024
    [Fact]
    public async Task AccountSwitchAbandonsPendingMigrationEvenWhenProfileCannotLoad()
    {
        var store = new MemoryProfiles { FailBeforeCommit = true };
        var storage = new MigrationStorage { Legacy = true };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.NotNull(storage.Pending);
        store.Unavailable = true;
        await model.RefreshAsync(UserProfileEndpointTests.Principal("bob"));
        Assert.False(model.IsLoaded);
        Assert.True(storage.Abandoned);
        store.Unavailable = store.FailBeforeCommit = false;
        await model.RefreshAsync(Alice);
        Assert.False(model.Value);
        Assert.True(storage.Legacy);
        Assert.Empty(store.Records);
    }

    // @spec UX-024 UX-028
    [Fact]
    public async Task FailedMigrationRetryKeepsRefetchedWinnerAndDisablesEditingWhenStorageIsUnavailable()
    {
        var store = new MemoryProfiles();
        var storage = new MigrationStorage { Legacy = false };
        var service = Service(store);
        storage.BeforeClaim = async () =>
        {
            var snapshot = await service.GetAsync(Alice);
            await service.PatchAsync(Alice, snapshot.ETag, Patch(true));
            store.FailBeforeCommit = true;
        };
        var model = Model(store, storage);
        await model.RefreshAsync(Alice);
        Assert.True(model.Value);
        Assert.False(model.IsLoaded);
        Assert.NotNull(model.Error);
        Assert.NotNull(model.MigrationError);
        Assert.False(storage.Completed);
        Assert.False(storage.Legacy);
    }

    // @spec UX-024 UX-028
    [Fact]
    public async Task MigrationScopeUsesOnlyValidatedAuthenticatedClaims()
    {
        var store = new MemoryProfiles { FailBeforeCommit = true };
        var storage = new MigrationStorage { Legacy = true };
        var model = Model(store, storage);
        ClaimsPrincipal WithUntrustedIdentity(string subject) => new([
            new ClaimsIdentity([new Claim("iss", "https://untrusted.test"), new Claim("sub", "shared")]),
            UserProfileEndpointTests.Principal(subject).Identities.Single()
        ]);
        await model.RefreshAsync(WithUntrustedIdentity("alice"));
        Assert.NotNull(storage.Pending);
        await model.RefreshAsync(WithUntrustedIdentity("bob"));
        Assert.True(storage.Abandoned);
        Assert.False(model.Value);
        Assert.Empty(store.Records);
    }

    internal static ClaimsPrincipal Alice => UserProfileEndpointTests.Principal("alice");
    internal static JsonElement Patch(bool value) =>
        JsonSerializer.SerializeToElement(new System.Text.Json.Nodes.JsonObject { ["settings"] = new System.Text.Json.Nodes.JsonObject { ["hideOfflineApps"] = value } });
    internal static UserProfileService Service(MemoryProfiles store, string instance = "instance-a") =>
        new(store, new UserProfileStoreOptions { InstanceId = instance });
    internal static BrowserOfflinePreference Model(MemoryProfiles store, MigrationStorage storage, string instance = "instance-a") =>
        new(Service(store, instance), storage, NullLogger<BrowserOfflinePreference>.Instance);

    internal sealed class MigrationStorage : IPreferenceMigrationStorage
    {
        public bool? Legacy { get; set; }
        public PreferenceMigration? Pending { get; private set; }
        public bool Completed { get; private set; }
        public bool Abandoned { get; private set; }
        public string? Failure { get; set; }
        public bool CleanupFailure { get; set; }
        public Func<Task>? BeforeClaim { get; set; }
        private string? pendingAccount;
        public Task AbandonForeignAsync(string account)
        {
            if (Failure is not null) throw new JSException(Failure);
            if (Pending is not null && !Completed && pendingAccount != account) Abandoned = true;
            return Task.CompletedTask;
        }
        public async Task<PreferenceMigration?> ClaimAsync(string scope, string account)
        {
            if (Failure is not null) throw new JSException(Failure);
            if (BeforeClaim is { } callback) { BeforeClaim = null; await callback(); }
            if (Completed) { await CompleteAsync(Pending!.Id); return null; }
            if (Abandoned) return null;
            if (Pending is not null && Pending.Scope != scope) { Abandoned = true; return null; }
            if (Pending is null && Legacy is { } value)
            {
                Pending = new(scope, Guid.NewGuid().ToString("D"), value);
                pendingAccount = account;
            }
            return Pending;
        }
        public Task CompleteAsync(string id)
        {
            Assert.Equal(Pending!.Id, id);
            Completed = true;
            if (CleanupFailure) throw new JSException("Cleanup failed.");
            Legacy = null;
            return Task.CompletedTask;
        }
    }

    internal sealed class MemoryProfiles : IUserProfileProvider
    {
        private readonly string instance;
        private readonly UserProfileChangeHub notifications = new();
        private TaskCompletionSource? nextReadGate;
        private TaskCompletionSource? nextWriteGate;

        public MemoryProfiles(string instance = "instance-a")
        {
            this.instance = instance;
            notifications.SetAvailable(true);
        }

        public UserProfileChangeSubscription Subscribe(UserProfileIdentity identity)
        {
            Interlocked.Increment(ref subscriptions);
            return new KubernetesUserProfileProvider(
                new UserProfileStoreOptions { InstanceId = instance, Namespace = "profiles" },
                null!, notifications).Subscribe(identity);
        }

        public ConcurrentDictionary<UserProfileIdentity, UserProfileRecord> Records { get; } = [];
        public int Writes { get; private set; }
        public bool Unavailable { get; set; }
        public bool FailAfterCommit { get; set; }
        public bool FailBeforeCommit { get; set; }
        public Task? ReadGate { get; set; }
        public Task? WriteGate { get; set; }
        public Action? AfterNextRead { get; set; }
        public TaskCompletionSource ReadCaptured { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteCaptured { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        private int subscriptions;
        public int Reads => Volatile.Read(ref reads);
        public int Subscriptions => Volatile.Read(ref subscriptions);

        public void PauseNextRead()
        {
            ReadCaptured = new(TaskCreationOptions.RunContinuationsAsynchronously);
            nextReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseRead() => nextReadGate!.TrySetResult();

        public void PauseNextWriteAfterCommit()
        {
            WriteCaptured = new(TaskCreationOptions.RunContinuationsAsynchronously);
            nextWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseWrite() => nextWriteGate!.TrySetResult();

        public void SetMonitoring(bool available) => notifications.SetAvailable(available);

        public void Notify(UserProfileIdentity identity)
        {
            using var bytes = new MemoryStream();
            Span<byte> length = stackalloc byte[sizeof(int)];
            foreach (var value in new[] { instance, identity.Issuer, identity.Subject })
            {
                var part = Encoding.UTF8.GetBytes(value);
                BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
                bytes.Write(length);
                bytes.Write(part);
            }
            notifications.Notify("profile-" + Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant());
        }

        public async Task<UserProfileRecord?> GetAsync(UserProfileIdentity identity, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref reads);
            var captured = Records.GetValueOrDefault(identity);
            if (nextReadGate is { } held && !ReadCaptured.Task.IsCompleted)
            {
                ReadCaptured.TrySetResult();
                await held.Task;
                return captured;
            }
            if (ReadGate is { } gate) await gate;
            if (Unavailable) throw new UserProfileUnavailableException("Storage unavailable.");
            var result = Records.GetValueOrDefault(identity);
            var afterRead = AfterNextRead;
            AfterNextRead = null;
            afterRead?.Invoke();
            return result;
        }
        public Task<UserProfileRecord> CreateAsync(UserProfileIdentity identity, JsonElement profile,
            JsonElement? migrationState = null, CancellationToken cancellationToken = default) =>
            Save(identity, null, profile, migrationState);
        public Task<UserProfileRecord> UpdateAsync(UserProfileIdentity identity, string expectedGeneration,
            JsonElement profile, JsonElement? migrationState, CancellationToken cancellationToken = default) =>
            Save(identity, expectedGeneration, profile, migrationState);
        private async Task<UserProfileRecord> Save(UserProfileIdentity identity, string? generation, JsonElement profile, JsonElement? migration)
        {
            if (WriteGate is { } gate) await gate;
            if (Unavailable || FailBeforeCommit) throw new UserProfileUnavailableException("Storage unavailable.");
            if (Records.GetValueOrDefault(identity)?.Generation != generation)
                throw new UserProfileConflictException("Concurrent write.");
            var record = new UserProfileRecord(instance, Guid.NewGuid().ToString("D"), profile.Clone(), migration?.Clone());
            Records[identity] = record;
            Writes++;
            if (FailAfterCommit) { FailAfterCommit = false; throw new UserProfileUnavailableException("Response lost."); }
            if (nextWriteGate is { } held && !WriteCaptured.Task.IsCompleted)
            {
                WriteCaptured.TrySetResult();
                await held.Task;
            }
            return record;
        }
    }
}
