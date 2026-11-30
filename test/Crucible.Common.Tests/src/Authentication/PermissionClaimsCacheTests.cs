// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using Microsoft.Extensions.Time.Testing;
using Crucible.Common.Authentication.Claims;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Crucible.Common.Tests.Authentication;

public class PermissionClaimsCacheTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private int _loads;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider _provider = null!;

    private PermissionClaimsCache NewCache(TimeSpan? expiration = null, TimeProvider? time = null)
    {
        var services = new ServiceCollection();
        if (time != null)
#pragma warning disable CS0618 // the memory cache reads its clock from this option, not from a registered TimeProvider
            services.AddMemoryCache(options => options.Clock = new TimeProviderClock(time));
#pragma warning restore CS0618
        services.AddHybridCache();
        services.AddScoped<LoadServices>();
        _provider = services.BuildServiceProvider();
        return new PermissionClaimsCache(
            _provider.GetRequiredService<HybridCache>(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new PermissionClaimsCacheOptions { Expiration = expiration ?? TimeSpan.FromMinutes(5) });
    }

    /// <summary>Stands in for an app's <c>DbContext</c>: a scoped service that knows when its scope is disposed.</summary>
    private sealed class LoadServices : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

#pragma warning disable CS0618
    private sealed class TimeProviderClock(TimeProvider time) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
#pragma warning restore CS0618

    private Func<LoadServices, Task<PermissionClaimsLoadResult>> Load(string value, bool cacheable = true) => _ =>
    {
        Interlocked.Increment(ref _loads);
        return Task.FromResult(new PermissionClaimsLoadResult([new Claim("permission", value)], cacheable));
    };

    private static string Value(IReadOnlyList<Claim> claims) => Assert.Single(claims).Value;

    [Fact]
    public async Task A_second_call_for_the_same_user_and_fingerprint_is_answered_from_the_cache()
    {
        var cache = NewCache();

        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("first"));
        var claims = await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"));

        Assert.Equal("first", Value(claims));
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task Parallel_misses_for_one_key_share_a_single_load()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int callers = 64;
        using var start = new Barrier(callers);

        async Task<PermissionClaimsLoadResult> SlowLoad(LoadServices _)
        {
            Interlocked.Increment(ref _loads);
            await gate.Task;
            return new PermissionClaimsLoadResult([new Claim("permission", "shared")]);
        }

        var calls = Enumerable.Range(0, callers)
            // a thread each, released together, so the calls really do race for the key
            .Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                return cache.GetOrLoadAsync<LoadServices>(UserA, "fp", SlowLoad);
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
            .ToArray();

        // every caller has either started the load or joined it before it is allowed to finish
        await WaitUntil(() => Volatile.Read(ref _loads) > 0);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, _loads);
        Assert.All(results, claims => Assert.Equal("shared", Value(claims)));
    }

    [Fact]
    public async Task Callers_arriving_while_a_load_is_running_wait_for_it_instead_of_loading()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<PermissionClaimsLoadResult> SlowLoad(LoadServices _)
        {
            Interlocked.Increment(ref _loads);
            await gate.Task;
            return new PermissionClaimsLoadResult([new Claim("permission", "shared")]);
        }

        var calls = Enumerable.Range(0, 20).Select(_ => cache.GetOrLoadAsync<LoadServices>(UserA, "fp", SlowLoad)).ToArray();

        Assert.All(calls, call => Assert.False(call.IsCompleted));
        gate.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task An_entry_is_loaded_again_once_it_expires()
    {
        var time = new FakeTimeProvider();
        var cache = NewCache(TimeSpan.FromMinutes(5), time);
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("first"));
        Assert.Equal("first", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"))));

        time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("second", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"))));
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task A_zero_expiration_keeps_nothing()
    {
        var cache = NewCache(TimeSpan.Zero);

        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("first"));
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"));

        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task A_negative_expiration_keeps_nothing()
    {
        var cache = NewCache(TimeSpan.FromSeconds(-5));

        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("first"));
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"));

        Assert.Equal(2, _loads);
    }

    /// <summary><see cref="Timeout.InfiniteTimeSpan"/> is -1 ms, but means "never expire", not "keep nothing".</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public async Task An_infinite_or_huge_expiration_keeps_entries_until_they_are_invalidated(long ticks)
    {
        var cache = NewCache(ticks == -1 ? Timeout.InfiniteTimeSpan : TimeSpan.FromTicks(ticks));
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("first"));

        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.Equal("first", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"))));

        await cache.Invalidate(UserA);
        Assert.Equal("second", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("second"))));
    }

    [Fact]
    public async Task Invalidating_a_user_drops_every_fingerprint_of_theirs_and_nobody_elses()
    {
        var cache = NewCache();
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp-1", Load("a1"));
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp-2", Load("a2"));
        await cache.GetOrLoadAsync<LoadServices>(UserB, "fp-1", Load("b1"));

        await cache.Invalidate(UserA);

        Assert.Equal("a1-new", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp-1", Load("a1-new"))));
        Assert.Equal("a2-new", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp-2", Load("a2-new"))));
        Assert.Equal("b1", Value(await cache.GetOrLoadAsync<LoadServices>(UserB, "fp-1", Load("b1-new"))));
        Assert.Equal(5, _loads);
    }

    [Fact]
    public async Task Invalidating_everything_drops_every_user()
    {
        var cache = NewCache();
        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("a"));
        await cache.GetOrLoadAsync<LoadServices>(UserB, "fp", Load("b"));

        await cache.InvalidateAll();

        Assert.Equal("a-new", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("a-new"))));
        Assert.Equal("b-new", Value(await cache.GetOrLoadAsync<LoadServices>(UserB, "fp", Load("b-new"))));
    }

    /// <summary>
    /// A load that read the database before a membership change must not be kept once the change has invalidated
    /// the user: a caller that joined it still receives it, but the next caller loads again.
    /// </summary>
    [Fact]
    public async Task Invalidating_during_a_load_keeps_that_loads_result_out_of_the_cache()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<PermissionClaimsLoadResult> StaleLoad(LoadServices _)
        {
            await gate.Task;
            return new PermissionClaimsLoadResult([new Claim("permission", "stale")]);
        }

        var inFlight = cache.GetOrLoadAsync<LoadServices>(UserA, "fp", StaleLoad);
        await cache.Invalidate(UserA);
        gate.SetResult();

        Assert.Equal("stale", Value(await inFlight));
        Assert.Equal("fresh", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("fresh"))));
    }

    [Fact]
    public async Task Invalidating_everything_during_a_load_keeps_that_loads_result_out_of_the_cache()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<PermissionClaimsLoadResult> StaleLoad(LoadServices _)
        {
            await gate.Task;
            return new PermissionClaimsLoadResult([new Claim("permission", "stale")]);
        }

        var inFlight = cache.GetOrLoadAsync<LoadServices>(UserA, "fp", StaleLoad);
        await cache.InvalidateAll();
        gate.SetResult();
        await inFlight;

        Assert.Equal("fresh", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("fresh"))));
    }

    [Fact]
    public async Task A_failed_load_is_not_cached_and_every_waiting_caller_sees_the_failure()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<PermissionClaimsLoadResult> FailingLoad(LoadServices _)
        {
            Interlocked.Increment(ref _loads);
            await gate.Task;
            throw new InvalidOperationException("database unavailable");
        }

        var first = cache.GetOrLoadAsync<LoadServices>(UserA, "fp", FailingLoad);
        var joined = cache.GetOrLoadAsync<LoadServices>(UserA, "fp", FailingLoad);
        gate.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => joined);
        Assert.Equal(1, _loads);

        Assert.Equal("recovered", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("recovered"))));
    }

    [Fact]
    public async Task A_result_marked_not_cacheable_is_shared_with_waiting_callers_but_not_kept()
    {
        var cache = NewCache();

        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("unknown user", cacheable: false));
        var claims = await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", Load("known user"));

        Assert.Equal("known user", Value(claims));
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task Different_fingerprints_for_one_user_are_separate_entries()
    {
        var cache = NewCache();
        var observer = PermissionClaimsFingerprint.Create(["observer"], []);
        var admin = PermissionClaimsFingerprint.Create(["administrator"], []);

        await cache.GetOrLoadAsync<LoadServices>(UserA, observer, Load("observer"));
        var claims = await cache.GetOrLoadAsync<LoadServices>(UserA, admin, Load("administrator"));

        Assert.Equal("administrator", Value(claims));
        Assert.Equal("observer", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, observer, Load("other"))));
        Assert.Equal(2, _loads);
    }

    /// <summary>
    /// The load runs in the first caller's own flow, not on a thread-pool work item, so it sees that caller's
    /// async-local state (which is how a request's <c>HttpContext</c> reaches its services) and may use its scoped
    /// services. HybridCache only moves the load off the caller when it is given a cancellable token.
    /// </summary>
    [Fact]
    public async Task The_load_runs_in_the_first_callers_flow()
    {
        var cache = NewCache();
        var request = new AsyncLocal<string?>();
        string? seenByLoad = null;

        async Task<PermissionClaimsLoadResult> LoadOnThisRequest(LoadServices _)
        {
            await Task.Yield();
            seenByLoad = request.Value;
            return new PermissionClaimsLoadResult([new Claim("permission", "loaded")]);
        }

        request.Value = "request-1";
        Assert.Equal("loaded", Value(await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", LoadOnThisRequest)));
        Assert.Equal("request-1", seenByLoad);
    }

    /// <summary>
    /// The load gets its service from a scope of its own, not the caller's, and that scope is disposed once the load
    /// finishes, so a load never depends on the request of whichever caller started it.
    /// </summary>
    [Fact]
    public async Task The_load_gets_its_service_from_a_scope_of_its_own()
    {
        var cache = NewCache();
        await using var request = _provider.CreateAsyncScope();
        var callersService = request.ServiceProvider.GetRequiredService<LoadServices>();
        LoadServices? loadsService = null;
        var disposedDuringLoad = true;

        await cache.GetOrLoadAsync<LoadServices>(UserA, "fp", services =>
        {
            loadsService = services;
            disposedDuringLoad = services.Disposed;
            return Task.FromResult(new PermissionClaimsLoadResult([new Claim("permission", "loaded")]));
        });

        Assert.NotNull(loadsService);
        Assert.NotSame(callersService, loadsService);
        Assert.False(disposedDuringLoad);
        Assert.True(loadsService.Disposed);
        Assert.False(callersService.Disposed);
    }

    [Fact]
    public void Fingerprints_ignore_order_duplicates_and_case_but_not_which_set_a_value_is_in()
    {
        Assert.Equal(
            PermissionClaimsFingerprint.Create(["Admin", "observer"], ["blue"]),
            PermissionClaimsFingerprint.Create(["observer", "admin", "ADMIN"], ["Blue"]));

        Assert.NotEqual(
            PermissionClaimsFingerprint.Create(["blue"], []),
            PermissionClaimsFingerprint.Create([], ["blue"]));

        Assert.NotEqual(
            PermissionClaimsFingerprint.Create(["a,b"]),
            PermissionClaimsFingerprint.Create(["a", "b"]));

        Assert.NotEqual(
            PermissionClaimsFingerprint.Create(ignoreCase: false, ["Admin"]),
            PermissionClaimsFingerprint.Create(ignoreCase: false, ["admin"]));

        Assert.Equal(PermissionClaimsFingerprint.Create([], null), PermissionClaimsFingerprint.Create(null, []));
    }

    [Fact]
    public void AddPermissionClaimsCache_registers_one_shared_cache()
    {
        using var provider = new ServiceCollection()
            .AddPermissionClaimsCache(options => options.Expiration = TimeSpan.FromSeconds(30))
            .BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<IPermissionClaimsCache>(), provider.GetRequiredService<IPermissionClaimsCache>());
    }

    /// <summary>
    /// The options are ordinary options: <c>services.Configure</c> and a later call's configure both apply, rather
    /// than the first registration's settings winning silently.
    /// </summary>
    [Fact]
    public void Every_configuration_of_the_options_applies_in_order()
    {
        var services = new ServiceCollection()
            .AddPermissionClaimsCache(options => options.Expiration = TimeSpan.FromSeconds(30));
        services.Configure<PermissionClaimsCacheOptions>(options => options.Expiration = TimeSpan.FromSeconds(60));
        services.AddPermissionClaimsCache(options => options.Expiration += TimeSpan.FromSeconds(60));
        using var provider = services.BuildServiceProvider();

        Assert.Equal(TimeSpan.FromSeconds(120), provider.GetRequiredService<IOptions<PermissionClaimsCacheOptions>>().Value.Expiration);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
