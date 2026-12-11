// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Crucible.Common.Testing;

/// <summary>Replaces the application's context registration with one that routes by test session.</summary>
public static class TestDatabaseServiceCollectionExtensions
{
    /// <summary>
    /// Replaces the application's registration of <typeparamref name="TContext"/> with one that resolves
    /// the database of the test that sent the request (<see cref="TestSessions.Resolve{TContext}"/>). Call
    /// it from <c>ConfigureTestServices</c>, after <see cref="TestSessionServiceCollectionExtensions.AddTestSessions"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="outsideARequest">
    /// For a host whose <c>Program.Main</c> resolves the context while it starts, outside any request (its
    /// <c>InitializeDatabase</c>): the session such a resolution gets, while it returns one. Return
    /// <see cref="PostgresTestDatabase{TContext}.HostSession"/> until the host has started and null after,
    /// so a stray resolution outside a request still fails loudly. Null (the default) always fails it.
    /// </param>
    /// <remarks>
    /// <para>
    /// Whatever provider or connection string any configuration source holds, the application's own
    /// registration is discarded before anything resolves it, so no request can reach a database the test
    /// does not own. Its factory, options and pool registrations go too: left in place, a stray resolution
    /// would reach a pooled context bound to a database no test owns, and a pool left without its options
    /// fails a host that validates its services when it is built (as a Development host does).
    /// </para>
    /// <para>
    /// A request's context resolves from the request scope, as production's does, so entity events reach
    /// the real handlers. A context made for <paramref name="outsideARequest"/> resolves from that session's
    /// own services instead, so the startup seed's entity events never reach the application's handlers or
    /// a test's recordings.
    /// </para>
    /// <para>
    /// Every request gets a new context, never a pooled one, so state the application's context carries
    /// from one lease to the next is not tested here; the README says where to test it.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddTestDatabase<TContext>(
        this IServiceCollection services,
        Func<ITestDatabaseSession<TContext>?>? outsideARequest = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        RemoveRegistrations<TContext>(services);

        services.AddScoped(provider => Create(provider, outsideARequest));

        return services;
    }

    /// <summary>
    /// As <see cref="AddTestDatabase{TContext}"/>, for an application that injects a base context type
    /// <typeparamref name="TService"/> whose provider-specific subclass <typeparamref name="TContext"/> owns
    /// the migrations. Both resolve to the same context.
    /// </summary>
    public static IServiceCollection AddTestDatabase<TService, TContext>(
        this IServiceCollection services,
        Func<ITestDatabaseSession<TContext>?>? outsideARequest = null)
        where TService : DbContext
        where TContext : TService
    {
        ArgumentNullException.ThrowIfNull(services);

        RemoveRegistrations<TService>(services);
        RemoveRegistrations<TContext>(services);

        services.AddScoped<TService>(provider => Create(provider, outsideARequest));
        services.AddScoped<TContext>(provider => (TContext)provider.GetRequiredService<TService>());

        return services;
    }

    private static TContext Create<TContext>(
        IServiceProvider provider,
        Func<ITestDatabaseSession<TContext>?>? outsideARequest)
        where TContext : DbContext
    {
        var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;

        if (request is null && outsideARequest?.Invoke() is { } host)
        {
            return host.CreateContext();
        }

        return provider.GetRequiredService<TestSessions>().Resolve<TContext>(request).CreateContext(provider);
    }

    private static void RemoveRegistrations<TContext>(IServiceCollection services) where TContext : DbContext
    {
        services.RemoveAll<TContext>();
        services.RemoveAll<IDbContextFactory<TContext>>();
        services.RemoveAll<DbContextOptions<TContext>>();
        services.RemoveAll<DbContextOptions>();
        // What AddDbContextPool and AddPooledDbContextFactory register besides; EF marks them internal API.
#pragma warning disable EF1001
        services.RemoveAll<IDbContextPool<TContext>>();
        services.RemoveAll<IScopedDbContextLease<TContext>>();
#pragma warning restore EF1001
    }
}
