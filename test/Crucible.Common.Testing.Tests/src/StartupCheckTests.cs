// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Crucible.Common.Testing.ProbeApi;
using Microsoft.EntityFrameworkCore;

namespace Crucible.Common.Testing.Tests;

/// <summary>A context with no entities and no migrations in its assembly.</summary>
public sealed class EmptyDbContext(DbContextOptions<EmptyDbContext> options) : DbContext(options);

/// <summary>
/// The checks a run makes on its template database before any test gets one, each on a server of its
/// own (a container per test here, so these are the slow ones).
/// </summary>
public class StartupCheckTests
{
    [Fact]
    public async Task A_context_that_ignores_the_postgres_configuration_is_refused()
    {
        await using var database = new PostgresTestDatabase<ProbeDbContext>(new()
        {
            Name = "wrong-provider",
            TestAssembly = "Crucible.Common.Testing.Tests",
            CreateContext = (_, _) => new ProbeDbContext(
                new DbContextOptionsBuilder<ProbeDbContext>().UseInMemoryDatabase("wrong-provider").Options)
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(database.BeginSessionAsync);

        Assert.StartsWith("The test database context runs on Microsoft.EntityFrameworkCore.InMemory, not Npgsql.", error.Message);
    }

    [Fact]
    public async Task A_template_with_no_migrations_applied_is_refused()
    {
        await using var database = new PostgresTestDatabase<EmptyDbContext>(new()
        {
            Name = "no-migrations",
            TestAssembly = "Crucible.Common.Testing.Tests",
            CreateContext = (configure, _) =>
            {
                var builder = new DbContextOptionsBuilder<EmptyDbContext>();
                configure(builder);

                return new EmptyDbContext(builder.Options);
            }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(database.BeginSessionAsync);

        Assert.Equal("No migrations were applied to the template database. Check MigrationsAssembly.", error.Message);
    }
}
