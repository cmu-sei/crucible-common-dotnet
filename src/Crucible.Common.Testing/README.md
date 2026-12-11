# Crucible.Common.Testing

The integration-test harness shared by the Crucible APIs. A test drives the application hosted in process
(`WebApplicationFactory`) through its real routes, middleware, claims transformer and handlers, over a
PostgreSQL database no other test can see. Only collaborators that leave the process are replaced.

Reference it from the test project. It brings `Microsoft.AspNetCore.Mvc.Testing` with its build targets,
which write the entry point's content-root manifest, so the test project needs no reference of its own. The
test project supplies `xunit.v3`; this package depends only on `xunit.v3.extensibility.core` and
`xunit.v3.assert`.

## What it provides

| Type | What it is |
| --- | --- |
| `PostgresTestDatabase<TContext>` | One `postgres:16-alpine` container per run, started on first use; the real migrations applied once to a template; each test's database cloned from it (`CREATE DATABASE ... TEMPLATE`) and dropped after. `HostSession()` is a database for a host whose `Program.Main` resolves the context at startup. |
| `DatabaseTestBase<TContext>` | `Session`, `Db`, `NewContext()`, `ReadBack(...)`, `Seed(...)`, `WaitUntil(...)`, `Ct`. |
| `ApiTestBase<TContext>` | Adds `ClientFor(user, name)`, `Client()`, `HubConnectionFor(path)`, `ReadAsync`, `AssertStatus`, `AssertProblem`, `AssertJsonError`, and the test's session in the host. |
| `TestSessions` | The tests a host is serving. Each request names its test in the `X-Test-Session` header, which picks the test's database and sends the host's log lines for it to that test's output. A test's teardown waits for its requests (hub disconnects included) before its database is dropped. |
| `CrucibleApiFactory<TEntryPoint>` | Optional base for the app's factory: `Sessions`, `OutboundHttp`, `Hub<THub>()`, one host built under a lock, `HasStarted`. |
| `AddTestSessions`, `AddTestDatabase`, `AddTestAuthentication`, `RemoveHostedServices`, `AddHubRecorder`, `AddStubHttpClientFactory`, `AddTestOutputLogging` | The registrations, for `ConfigureTestServices`. |
| `TestAuthHandler` | Mints the identity a validated token would carry from `X-Test-User`, `X-Test-Name`, `X-Test-Email`, `X-Test-Scope`, `X-Test-Claim` and `X-Test-Json-Claim` (the last two only with `ClaimHeaders = true`), with scopes from `Authorization:AuthorizationScope`. |
| `HubRecorder<THub>`, `HubHarness`, `StubHttpMessageHandler`, `StubHttpClientFactory`, `RecordingLogger`, `Waits` | Recorders and stubs for hubs, outbound HTTP and logs. |

## A factory

```csharp
public sealed class AppFactory(IMessageSink diagnostics) : CrucibleApiFactory<Program>(diagnostics)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);   // sessions, the outbound HTTP stub, no hosted services

        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TestConfiguration.Values));

        builder.ConfigureTestServices(services =>
        {
            services.AddTestDatabase<AppDbContext>(() => HasStarted ? null : DatabaseFixture.Server.HostSession());
            services.AddTestAuthentication(options =>
            {
                options.Schemes.Clear();
                options.Schemes.Add("Bearer");   // the app's own scheme gets the test handler
            });
            services.AddHubRecorder(Hub<AppHub>());
        });
    }
}
```

Register it and the database fixture as xunit assembly fixtures. The `IMessageSink` xunit passes to the
factory is where host log lines that no test owns go (startup, background work); run with
`--xunit-diagnostics on` to see them. Each test's own host log lines are in its output.

## Tests of the harness

`test/Crucible.Common.Testing.Tests` in this repository, against the small API in
`test/Crucible.Common.Testing.ProbeApi`. Docker must be running.
