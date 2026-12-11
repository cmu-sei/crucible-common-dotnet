// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

[assembly: AssemblyFixture(typeof(ProbeDatabase))]
[assembly: AssemblyFixture(typeof(ProbeAppFactory))]

namespace Crucible.Common.Testing.Tests.Support;

/// <summary>A marker each session's services hold, so a test can tell which services a context got.</summary>
public sealed class SessionMarker : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Set when the session's services are disposed.</summary>
    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

/// <summary>The run's PostgreSQL server for the probe API, as an application's <c>DatabaseFixture</c> is.</summary>
public sealed class ProbeDatabase : ITestDatabaseSessionSource<ProbeDbContext>, IAsyncLifetime
{
    /// <summary>Static, because the factory's startup gate reaches its host session (the standard's step 1B).</summary>
    public static PostgresTestDatabase<ProbeDbContext> Server { get; } = new(new()
    {
        Name = "probe",
        TestAssembly = "Crucible.Common.Testing.Tests",
        CreateContext = (configure, services) =>
        {
            var builder = new DbContextOptionsBuilder<ProbeDbContext>();
            configure(builder);

            return new ProbeDbContext(builder.Options) { ServiceProvider = services };
        },
        CreateServices = () => new ServiceCollection().AddSingleton<SessionMarker>().BuildServiceProvider()
    });

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public Task<ITestDatabaseSession<ProbeDbContext>> BeginSessionAsync() => Server.BeginSessionAsync();

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}

/// <summary>The run-wide host over the probe API, built the way an application's factory is.</summary>
public sealed class ProbeAppFactory(IMessageSink diagnostics) : CrucibleApiFactory<Program>(diagnostics)
{
    public const string Scope = "probe-api";

    public const string Issuer = "https://issuer.test";

    /// <summary>Names this factory's host to the probe, whose startup records are kept per host.</summary>
    public string HostId { get; } = Guid.NewGuid().ToString("n");

    protected override IReadOnlyDictionary<string, Uri> HttpClientBaseAddresses { get; } =
        new Dictionary<string, Uri> { ["upstream"] = new("http://upstream.test/") };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseEnvironment("Production");
        builder.UseSetting("Authorization:AuthorizationScope", Scope);
        builder.UseSetting("Probe:HostId", HostId);

        builder.ConfigureTestServices(services =>
        {
            services.AddTestDatabase<ProbeDbContext>(() => HasStarted ? null : ProbeDatabase.Server.HostSession());

            services.AddTestAuthentication(options =>
            {
                options.Schemes.Clear();
                options.Schemes.Add("Bearer");
                options.Issuer = Issuer;
                options.UserFromBearer = true;
                options.ClaimHeaders = true;
            });

            services.AddHubRecorder(Hub<ProbeHub>());
        });
    }
}

/// <summary>The probe's thin <c>ApiTestBase</c>, as an application's is.</summary>
public abstract class ProbeTestBase(ProbeDatabase database, ProbeAppFactory factory)
    : ApiTestBase<ProbeDbContext>(database, factory)
{
    protected ProbeAppFactory Factory { get; } = factory;

    protected ProbeDatabase Database { get; } = database;
}

/// <summary>The probe's thin <c>DatabaseTestBase</c>.</summary>
public abstract class ProbeDatabaseTestBase(ProbeDatabase database) : DatabaseTestBase<ProbeDbContext>(database)
{
    protected ProbeDatabase Database { get; } = database;
}
