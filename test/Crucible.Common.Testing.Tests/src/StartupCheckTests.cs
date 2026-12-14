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
    [Theory]
    [InlineData("Probe")]
    [InlineData("pro\"be")]
    [InlineData("a_name_long_enough_to_be_cut_short_by_postgres")]
    [InlineData("probe\n")]
    public void A_name_that_cannot_prefix_a_database_name_is_refused(string name)
    {
        var error = Assert.Throws<ArgumentException>(() => new PostgresTestDatabase<ProbeDbContext>(new()
        {
            Name = name,
            TestAssembly = "Crucible.Common.Testing.Tests",
            CreateContext = (_, _) => throw new InvalidOperationException("never reached")
        }));

        Assert.StartsWith("Name must be at most 40 lower-case letters", error.Message);
    }

    [Fact]
    public async Task A_context_that_ignores_the_postgres_configuration_is_refused()
    {
        await using var database = new PostgresTestDatabase<ProbeDbContext>(new()
        {
            Name = "wrong_provider",
            TestAssembly = "Crucible.Common.Testing.Tests",
            CreateContext = (_, _) => new ProbeDbContext(
                new DbContextOptionsBuilder<ProbeDbContext>().UseInMemoryDatabase("wrong-provider").Options)
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(database.BeginSessionAsync);

        Assert.StartsWith("The test database context runs on Microsoft.EntityFrameworkCore.InMemory, not Npgsql.", error.Message);
    }

    [Fact]
    public async Task A_context_that_brings_its_own_postgres_connection_is_refused_before_migrating()
    {
        await using var database = new PostgresTestDatabase<ProbeDbContext>(new()
        {
            Name = "own_connection",
            TestAssembly = "Crucible.Common.Testing.Tests",
            CreateContext = (_, _) => new ProbeDbContext(new DbContextOptionsBuilder<ProbeDbContext>()
                .UseNpgsql("Host=developer.invalid;Port=5432;Database=someone_elses;Password=secret").Options)
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(database.BeginSessionAsync);

        Assert.StartsWith("The test database context connects to developer.invalid:5432/someone_elses, not the test server's", error.Message);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_with_no_migrations_applied_is_refused()
    {
        await using var database = new PostgresTestDatabase<EmptyDbContext>(new()
        {
            Name = "no_migrations",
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
