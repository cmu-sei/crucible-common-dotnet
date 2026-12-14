// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Xunit.Sdk;

namespace Crucible.Common.Testing;

/// <summary>
/// The part of a Crucible application's test factory that is the same in every application: the host's
/// <see cref="TestSessions"/>, the outbound HTTP stub, the hub recorders, and building the host once.
/// </summary>
/// <remarks>
/// <para>
/// The application's factory derives from this, overrides <see cref="ConfigureWebHost"/> calling
/// <c>base</c> first, and adds what is its own (configuration, the context registration, the
/// authentication schemes, hub recorders, app fakes). An xunit fixture constructor can take an
/// <see cref="IMessageSink"/> to pass here, which is where host log lines no test owns go.
/// </para>
/// <para>
/// Optional: a factory that derives from <see cref="WebApplicationFactory{TEntryPoint}"/> directly can
/// make the same registrations through <see cref="TestSessionServiceCollectionExtensions.AddTestSessions"/>
/// and <see cref="TestHostServiceCollectionExtensions"/>.
/// </para>
/// </remarks>
/// <typeparam name="TEntryPoint">A type in the application's entry assembly, usually its <c>Program</c>.</typeparam>
public abstract class CrucibleApiFactory<TEntryPoint>(IMessageSink? diagnostics = null)
    : WebApplicationFactory<TEntryPoint>, ITestHttpHost
    where TEntryPoint : class
{
    private readonly ConcurrentDictionary<Type, object> _hubs = new();
    private readonly Lock _creating = new();
    private IHost? _host;
    private volatile bool _started;

    /// <summary>The tests the host is serving; <see cref="ApiTestBase{TContext}"/> opens each one's session.</summary>
    public TestSessions Sessions { get; } = new(diagnostics);

    /// <summary>
    /// Every request the application sends through <see cref="IHttpClientFactory"/>. A test reads it by
    /// naming a url of its own, never by count, since the host is shared.
    /// </summary>
    public StubHttpMessageHandler OutboundHttp { get; } = new();

    /// <summary>
    /// True once the host has started, which is after <c>Program.Main</c> has run (its
    /// <c>InitializeDatabase</c> included): what an <c>outsideARequest</c> gate for
    /// <see cref="TestDatabaseServiceCollectionExtensions.AddTestDatabase{TContext}"/> reads.
    /// </summary>
    public bool HasStarted => _started;

    /// <summary>
    /// The base addresses of the named <see cref="IHttpClientFactory"/> clients production configures,
    /// which the stub factory replacing it gives the same names.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, Uri>? HttpClientBaseAddresses => null;

    /// <summary>Removes the application's hosted services (<see cref="TestHostServiceCollectionExtensions.RemoveHostedServices"/>). On by default.</summary>
    protected virtual bool RemovesHostedServices => true;

    /// <summary>What the application broadcast through hub <typeparamref name="THub"/>, per audience.</summary>
    /// <remarks>Register it in the host with <see cref="TestHostServiceCollectionExtensions.AddHubRecorder{THub}"/>.</remarks>
    public HubRecorder<THub> Hub<THub>() where THub : Hub =>
        (HubRecorder<THub>)_hubs.GetOrAdd(typeof(THub), _ => new HubRecorder<THub>());

    /// <summary>
    /// Registers <see cref="Sessions"/>, the outbound HTTP stub and, unless <see cref="RemovesHostedServices"/>
    /// is off, removes hosted services. Call <c>base</c> first from an override.
    /// </summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureTestServices(services =>
        {
            services.AddTestSessions(Sessions, ConfigureTestSessions);
            services.AddStubHttpClientFactory(OutboundHttp, HttpClientBaseAddresses);

            if (RemovesHostedServices)
            {
                services.RemoveHostedServices();
            }
        });
    }

    /// <summary>Adjusts the options of <see cref="TestSessionServiceCollectionExtensions.AddTestSessions"/>.</summary>
    protected virtual void ConfigureTestSessions(TestSessionOptions options)
    {
    }

    /// <summary>Builds the one host, under a lock, and hands it to every caller.</summary>
    /// <remarks>
    /// <c>WebApplicationFactory.StartServer</c> takes no lock, so two tests asking for their first client at
    /// once would each build a host (each running <c>Program.Main</c>), and the run would continue on two
    /// of them. Every way into the host (<c>CreateClient</c> in any overload, <c>Services</c>,
    /// <c>Server</c>) goes through <c>StartServer</c> to here, so this lock covers them all.
    /// <c>base.CreateHost</c> returns once the host has started, and a deferred host starts only after
    /// <c>Main</c> has run.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// A factory made from this one by <c>WithWebHostBuilder</c> exists. It would get this factory's one
    /// host, built without its configuration, and stop that host when disposed.
    /// </exception>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        if (Factories.Count > 0)
        {
            throw new NotSupportedException(
                $"{GetType().Name} builds one host and hands it to every caller, so a factory made by " +
                "WithWebHostBuilder would get that host without its own configuration. Derive a factory " +
                "that overrides ConfigureWebHost instead, and use it as a class fixture.");
        }

        lock (_creating)
        {
            if (_host is null)
            {
                _host = base.CreateHost(builder);
                _started = true;
            }

            return _host;
        }
    }
}
