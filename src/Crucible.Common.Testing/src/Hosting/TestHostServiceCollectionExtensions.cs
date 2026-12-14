// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Crucible.Common.Testing;

/// <summary>The replacements every Crucible test host makes for collaborators that leave the process.</summary>
public static class TestHostServiceCollectionExtensions
{
    /// <summary>
    /// Removes the application's hosted services. They start in the background and reach for databases
    /// and services no test owns; each gets a test of its own that drives it directly.
    /// </summary>
    public static IServiceCollection RemoveHostedServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<IHostedService>();

        return services;
    }

    /// <summary>
    /// Registers <paramref name="recorder"/> as the hub context of <typeparamref name="THub"/>, so what the
    /// application broadcasts is recorded per audience.
    /// </summary>
    /// <remarks>
    /// SignalR registers hub contexts as an open generic, which removing a closed type cannot match; this
    /// closed registration wins on resolution. A per-class factory whose tests connect real clients keeps
    /// that hub's real context instead.
    /// </remarks>
    public static IServiceCollection AddHubRecorder<THub>(this IServiceCollection services, HubRecorder<THub> recorder)
        where THub : Hub
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(recorder);

        services.AddSingleton<IHubContext<THub>>(recorder);

        return services;
    }

    /// <summary>
    /// Replaces <see cref="IHttpClientFactory"/> with one whose every client sends through
    /// <paramref name="handler"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="handler">The stub every outbound request reaches.</param>
    /// <param name="baseAddresses">
    /// The base addresses of named clients that production configures (<c>AddHttpClient(name, configure)</c>),
    /// which are lost with the factory it replaces.
    /// </param>
    public static IServiceCollection AddStubHttpClientFactory(
        this IServiceCollection services,
        HttpMessageHandler handler,
        IReadOnlyDictionary<string, Uri>? baseAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);

        services.RemoveAll<IHttpClientFactory>();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler, baseAddresses));

        return services;
    }
}
