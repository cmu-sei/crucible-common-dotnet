# Crucible.Common.Testing

The integration-test harness shared by the Crucible APIs. A test drives the application hosted in process
(`WebApplicationFactory`) through its real routes, middleware, claims transformer and handlers, over a
PostgreSQL database no other test can see. Only collaborators that leave the process are replaced.

Reference it from the test project. It brings `Microsoft.AspNetCore.Mvc.Testing` with its build targets,
which write the entry point's content-root manifest, so the test project needs no reference of its own. The
test project supplies `xunit.v3`; this package depends only on `xunit.v3.extensibility.core` and
`xunit.v3.assert`.

Its dependencies on EF Core and Npgsql (10.0), xunit (4.0) and NSubstitute (6.0) are the lowest releases of
each, so the test project runs the versions the application and the test project already pin. One case needs a
reference of its own: an application whose EF Core Relational version comes only from a reference with
`PrivateAssets="all"` (`Microsoft.EntityFrameworkCore.Design`). That version doesn't reach the test project,
which then resolves a lower one, and the build warns with MSB3277. Reference
`Microsoft.EntityFrameworkCore.Relational` at the application's version in the test project.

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

## What tests on one host share

The database and the log output are per test. The factory's `OutboundHttp` and `Hub<THub>()` are not: one
of each serves every test on the host, in parallel. On them:

- Arrange answers on `OutboundHttp` by an absolute url no other test uses (`Respond`, `RespondJson`, ...).
  Route rules and `AnswersWith` responders match any request, so put them on a handler the test owns
  (`new StubHttpMessageHandler()` handed to the code under test, or a per-class factory).
- Read recordings by something the test owns: its url (`Requests`, `Sent`), its group or user id
  (`ToGroup`, `ToUser`). Never by count, position or "nothing else was sent", and not from `Calls`,
  `ToAll()` or the client factory's `Names`, which hold every test's.
- `HubRecorder.FailsFor` fails that group's sends for every test, so name a group only that test uses.

## What the database registration does not test

`AddTestDatabase` replaces the application's context registration, pooled or not, with a new context
per request over the test's own database. API tests therefore never reuse a pooled instance, and never
run the application's own lease code (`AddEventPublishingDbContextFactory`'s, for example). EF Core
resets its own state when a context returns to the pool, but not fields the context adds, so state
left on a pooled context passes every API test. Test that where the field lives: build the real
pooled registration, resolve the context in one DI scope, dispose the scope, resolve it in a second,
and assert it is the same instance (`ContextId.Lease` 2) with the field reset. Use DI scopes rather
than two HTTP requests: TestServer completes a response before the request scope, and so the lease,
is disposed.

## Tests of the harness

`test/Crucible.Common.Testing.Tests` in this repository, against the small API in
`test/Crucible.Common.Testing.ProbeApi`. Docker must be running.
