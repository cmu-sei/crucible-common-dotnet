// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Crucible.Common.Testing;

/// <summary>What <see cref="PostgresTestDatabase{TContext}"/> needs from the application.</summary>
public sealed class PostgresTestDatabaseOptions<TContext> where TContext : DbContext
{
    /// <summary>
    /// The prefix of every database name: <c>{Name}_template</c> and <c>{Name}_test_N</c>. Lower-case
    /// letters, digits and <c>_</c>, at most 40 characters (PostgreSQL cuts names at 63 bytes), for
    /// example <c>player</c>.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The test assembly's name, for example <c>Player.Api.Tests</c>. It opens the provider banner
    /// (<see cref="PostgresTestDatabase{TContext}.Banner"/>) that CI greps for.
    /// </summary>
    public required string TestAssembly { get; init; }

    /// <summary>
    /// The assembly holding the migrations, when it is not the context's own:
    /// <c>{App}.Api.Migrations.PostgreSQL</c>, as production's <c>DatabaseExtensions</c> computes it.
    /// Null when the migrations live in the context's assembly.
    /// </summary>
    public string? MigrationsAssembly { get; init; }

    /// <summary>
    /// Builds a context wired the way production wires it (the entity event interceptor attached, the
    /// <c>ServiceProvider</c> set) over the provider configuration it is given, resolving from the services
    /// it is given. The app's <c>&lt;App&gt;ContextFactory.CreateContext</c>.
    /// </summary>
    public required Func<Action<DbContextOptionsBuilder<TContext>>, IServiceProvider, TContext> CreateContext { get; init; }

    /// <summary>
    /// Builds the services a session's own contexts resolve from, such as the substituted mediator tests
    /// assert on. Called once per session, which owns what it returns and disposes it with the session.
    /// The app's <c>&lt;App&gt;ContextFactory.CreateServices</c>. Optional: without it a session's
    /// services hold logging only.
    /// </summary>
    public Func<IServiceProvider>? CreateServices { get; init; }
}

/// <summary>
/// One PostgreSQL server for the whole run, migrated once into a template, from which each test's
/// database is cloned.
/// </summary>
/// <remarks>
/// <para>
/// <c>CREATE DATABASE ... TEMPLATE</c> is a file copy, so a test's database costs milliseconds where
/// running the migrations costs seconds. It is real isolation rather than a shared database with a
/// rollback, so <c>SaveChanges</c> behaves as it does in production; see
/// <see cref="ITestDatabaseSession{TContext}"/>.
/// </para>
/// <para>
/// The container starts on the first request for a session, not when the fixture is built. An assembly
/// fixture that throws in <c>InitializeAsync</c> fails every test in the assembly, so starting eagerly
/// would stop a contributor without Docker from running the tests that need no database. The start is
/// cached, faulted included, so a machine without Docker gets one attempt and one clear error.
/// </para>
/// <para>
/// The migrations of every Crucible API emit <c>CREATE EXTENSION "uuid-ossp"</c>, which requires
/// superuser. The default <c>postgres</c> user of the official image is one, so the container must not
/// be reconfigured to a restricted role.
/// </para>
/// </remarks>
public sealed class PostgresTestDatabase<TContext> : ITestDatabaseSessionSource<TContext>, IAsyncDisposable
    where TContext : DbContext
{
    /// <summary>The image every Crucible suite runs against, so they prove things against one server.</summary>
    public const string PostgresImage = "postgres:16-alpine";

    /// <summary>Cloning and dropping connect here, never to the database being cloned or dropped.</summary>
    private const string MaintenanceDatabase = "postgres";

    private readonly PostgresTestDatabaseOptions<TContext> _options;
    private readonly string _templateDatabase;
    private readonly Lazy<Task> _started;
    private readonly Lazy<Task<ITestDatabaseSession<TContext>>> _hostSession;
    private PostgreSqlContainer? _container;
    private int _databaseCount;

    /// <summary>Creates the run's database server; nothing starts until the first session.</summary>
    public PostgresTestDatabase(PostgresTestDatabaseOptions<TContext> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name);

        if (!System.Text.RegularExpressions.Regex.IsMatch(options.Name, "^[a-z0-9_]{1,40}\\z"))
        {
            throw new ArgumentException(
                "Name must be at most 40 lower-case letters, digits and '_': it prefixes database names, " +
                "which PostgreSQL cuts at 63 bytes.",
                nameof(options));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(options.TestAssembly);
        ArgumentNullException.ThrowIfNull(options.CreateContext);

        _options = options;
        _templateDatabase = $"{options.Name}_template";
        _started = new Lazy<Task>(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        _hostSession = new Lazy<Task<ITestDatabaseSession<TContext>>>(BeginSessionAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The migrations the template database holds, once the server has started: for the harness's own
    /// tests, which check that the real migration history is in force.
    /// </summary>
    public IReadOnlyList<string> AppliedMigrations { get; private set; } = [];

    /// <summary>
    /// The line every run prints once the template is migrated and checked, as a console line and as an
    /// xUnit diagnostic message. CI greps for it, so a harness change cannot silently stop exercising the
    /// production database provider.
    /// </summary>
    public static string Banner(string testAssembly) =>
        $"[{testAssembly}] database provider: PostgreSQL ({PostgresImage}, real migrations)";

    /// <summary>Hands out an isolated database for a single test, starting PostgreSQL on first call.</summary>
    public async Task<ITestDatabaseSession<TContext>> BeginSessionAsync()
    {
        await _started.Value;

        var databaseName = $"{_options.Name}_test_{Interlocked.Increment(ref _databaseCount)}";

        await ExecuteMaintenanceAsync($"""CREATE DATABASE "{databaseName}" TEMPLATE "{_templateDatabase}";""");

        return new Session(this, databaseName, CreateServices());
    }

    /// <summary>
    /// One database for a host whose <c>Program.Main</c> resolves the context while the host starts,
    /// outside any request (its <c>InitializeDatabase</c>), created on first call and never dropped: the
    /// container goes at the end of the run. Blocking, because the host is built inside
    /// <c>ConfigureWebHost</c>; called there, tests that need no database still run without Docker.
    /// </summary>
    /// <remarks>
    /// Never point a host at the template instead: a connection to it makes every later clone fail.
    /// </remarks>
    public ITestDatabaseSession<TContext> HostSession() => _hostSession.Value.GetAwaiter().GetResult();

    /// <summary>Stops and removes the container, if a session ever started it.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_hostSession.IsValueCreated && _hostSession.Value.IsCompletedSuccessfully)
            {
                await DisposeServicesAsync(_hostSession.Value.Result.Services);
            }
        }
        finally
        {
            if (_container is not null)
            {
                await _container.DisposeAsync();
            }
        }
    }

    /// <remarks>
    /// No cancellation token: the one available belongs to whichever test asked first, and cancelling
    /// that test would poison the cached start for every test after it. The container has its own
    /// start timeout.
    /// </remarks>
    private async Task StartAsync()
    {
        try
        {
            // Built here rather than in a field initializer: Build() resolves the Docker endpoint, and a
            // throw from a constructor would defeat the one clear error below.
            _container = new PostgreSqlBuilder(PostgresImage).WithDatabase(_templateDatabase).Build();
            await _container.StartAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not start {PostgresImage} in Docker, which these tests require. There is " +
                "deliberately no in-memory or SQLite fallback: one would report a green run that never " +
                "touched the database production uses. Start Docker and run again.",
                ex);
        }

        var templateServices = CreateServices();

        try
        {
            await using (var context = CreateContextFor(_templateDatabase, templateServices))
            {
                // Before migrating: on a provider that isn't relational, MigrateAsync would throw first,
                // with a message that doesn't say the context ignored the configuration it was given.
                if (!context.Database.IsNpgsql())
                {
                    throw new InvalidOperationException(
                        $"The test database context runs on {context.Database.ProviderName}, not Npgsql. " +
                        "CreateContext must apply the configuration it is given.");
                }

                // Also before migrating: a context on Npgsql that brought its own connection string (a
                // developer's database, say) would otherwise have the migrations run against it.
                RefuseUnlessTemplate(context.Database.GetDbConnection().ConnectionString);

                await context.Database.MigrateAsync();

                var pending = (await context.Database.GetPendingMigrationsAsync()).ToArray();

                if (pending.Length > 0)
                {
                    throw new InvalidOperationException(
                        $"The template database still has pending migrations: {string.Join(", ", pending)}.");
                }

                AppliedMigrations = [.. await context.Database.GetAppliedMigrationsAsync()];

                if (AppliedMigrations.Count == 0)
                {
                    throw new InvalidOperationException(
                        "No migrations were applied to the template database. Check MigrationsAssembly.");
                }
            }
        }
        finally
        {
            await DisposeServicesAsync(templateServices);
        }

        // Load-bearing. CREATE DATABASE ... TEMPLATE fails while any session is connected to the
        // template, and disposing a connection returns it to the pool rather than closing it.
        await using (var pooled = new NpgsqlConnection(ConnectionStringFor(_templateDatabase)))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        AnnounceProvider(Banner(_options.TestAssembly));
    }

    /// <summary>
    /// Throws unless <paramref name="connectionString"/> names this run's server and template database.
    /// Names only where it points, never the credentials.
    /// </summary>
    private void RefuseUnlessTemplate(string? connectionString)
    {
        var expected = new NpgsqlConnectionStringBuilder(ConnectionStringFor(_templateDatabase));
        var actual = new NpgsqlConnectionStringBuilder(connectionString ?? string.Empty);

        if (!string.Equals(actual.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
            actual.Port != expected.Port ||
            !string.Equals(actual.Database, expected.Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The test database context connects to {actual.Host}:{actual.Port}/{actual.Database}, not the " +
                $"test server's {expected.Host}:{expected.Port}/{expected.Database}, so the migrations were not " +
                "run. CreateContext must apply the configuration it is given.");
        }
    }

    /// <summary>
    /// Sent as an xUnit diagnostic message as well as written to the console, so it reaches the log
    /// whichever way the run reports.
    /// </summary>
    private static void AnnounceProvider(string banner)
    {
        Console.WriteLine(banner);
        TestContext.Current.SendDiagnosticMessage(banner);
    }

    private static async ValueTask DisposeServicesAsync(IServiceProvider services)
    {
        switch (services)
        {
            case IAsyncDisposable disposable:
                await disposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private IServiceProvider CreateServices() =>
        _options.CreateServices?.Invoke() ?? new ServiceCollection().AddLogging().BuildServiceProvider();

    private string ConnectionStringFor(string databaseName) =>
        new NpgsqlConnectionStringBuilder(Container.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;

    private PostgreSqlContainer Container =>
        _container ?? throw new InvalidOperationException("The PostgreSQL container has not started.");

    private TContext CreateContextFor(string databaseName, IServiceProvider services) =>
        _options.CreateContext(
            builder => builder.UseNpgsql(
                ConnectionStringFor(databaseName),
                npgsql =>
                {
                    if (_options.MigrationsAssembly is not null)
                    {
                        npgsql.MigrationsAssembly(_options.MigrationsAssembly);
                    }
                }),
            services);

    private async Task ExecuteMaintenanceAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionStringFor(MaintenanceDatabase));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task DropDatabaseAsync(string databaseName)
    {
        // Only this database's pool. ClearAllPools would churn connections of tests running in parallel.
        await using (var pooled = new NpgsqlConnection(ConnectionStringFor(databaseName)))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        // FORCE (PostgreSQL 13+) terminates any lingering session rather than failing the drop, which
        // keeps teardown from turning into a flaky failure in an unrelated test.
        await ExecuteMaintenanceAsync($"""DROP DATABASE IF EXISTS "{databaseName}" WITH (FORCE);""");
    }

    private sealed class Session(
        PostgresTestDatabase<TContext> database,
        string databaseName,
        IServiceProvider services) : ITestDatabaseSession<TContext>
    {
        public IServiceProvider Services { get; } = services;

        public string DatabaseName { get; } = databaseName;

        public string ConnectionString => database.ConnectionStringFor(DatabaseName);

        public TContext CreateContext() => CreateContext(Services);

        public TContext CreateContext(IServiceProvider services) =>
            database.CreateContextFor(DatabaseName, services);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await database.DropDatabaseAsync(DatabaseName);
            }
            finally
            {
                await DisposeServicesAsync(Services);
            }
        }
    }
}
