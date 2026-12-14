// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Crucible.Common.Testing;

/// <summary>Options for <see cref="TestSessionServiceCollectionExtensions.AddTestSessions"/>.</summary>
public sealed class TestSessionOptions
{
    /// <summary>
    /// Keep the logger providers the application registered (the console provider, OpenTelemetry's)
    /// beside the per-test one. Off by default: their output is the whole run's log, unattributed.
    /// </summary>
    public bool KeepLoggerProviders { get; set; }
}

/// <summary>Registers a host's <see cref="TestSessions"/>.</summary>
public static class TestSessionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <paramref name="sessions"/> in the host: the request counter in front of the application's
    /// pipeline, and the logger provider that sends each host log line to the output of the test that made
    /// the request. Call it from <c>ConfigureTestServices</c>.
    /// </summary>
    public static IServiceCollection AddTestSessions(
        this IServiceCollection services,
        TestSessions sessions,
        Action<TestSessionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(sessions);

        var options = new TestSessionOptions();
        configure?.Invoke(options);

        services.AddSingleton(sessions);
        services.AddHttpContextAccessor();

        // First, so the count covers every other startup filter's middleware too.
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(new SessionRequestCounter(sessions)));

        if (!options.KeepLoggerProviders)
        {
            services.RemoveAll<ILoggerProvider>();
        }

        services.AddSingleton<ILoggerProvider, TestSessionLoggerProvider>();

        return services;
    }

    /// <summary>
    /// Sends every log line of a service provider built inside a test (an <c>ApiTestHost</c>) to
    /// <paramref name="output"/>.
    /// </summary>
    public static IServiceCollection AddTestOutputLogging(this IServiceCollection services, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);

        services.AddLogging();
        services.AddSingleton<ILoggerProvider>(new TestOutputLoggerProvider(output));

        return services;
    }
}
