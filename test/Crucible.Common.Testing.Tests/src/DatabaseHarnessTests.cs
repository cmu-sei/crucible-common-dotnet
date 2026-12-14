// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Crucible.Common.Testing.Tests;

public class DatabaseHarnessTests(ProbeDatabase database) : ProbeDatabaseTestBase(database)
{
    [Fact]
    public async Task A_session_gets_a_database_of_its_own()
    {
        await using var other = await Database.BeginSessionAsync();
        await using var otherDb = other.CreateContext();

        await Seed(new Item { Id = Guid.NewGuid(), Name = "mine" });

        Assert.NotEqual(Session.DatabaseName, other.DatabaseName);
        Assert.Empty(await otherDb.Items.ToListAsync(Ct));
    }

    [Fact]
    public async Task The_template_carries_the_real_migrations_so_a_unique_index_refuses_a_duplicate()
    {
        await Seed(new Item { Id = Guid.NewGuid(), Name = "duplicate" });

        await using var db = NewContext();
        db.Items.Add(new Item { Id = Guid.NewGuid(), Name = "duplicate" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains(ProbeDatabase.Server.AppliedMigrations, x => x.EndsWith("_Initial", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_context_made_by_the_test_resolves_from_its_session_services()
    {
        var stored = await ReadBack(db => Task.FromResult(db.ServiceProvider));

        Assert.Same(Session.Services, stored);
        Assert.Same(Session.Services.GetRequiredService<SessionMarker>(), stored!.GetRequiredService<SessionMarker>());
    }

    [Fact]
    public async Task Each_session_gets_services_of_its_own()
    {
        await using var other = await Database.BeginSessionAsync();

        Assert.NotSame(
            Session.Services.GetRequiredService<SessionMarker>(),
            other.Services.GetRequiredService<SessionMarker>());
    }

    [Fact]
    public async Task Ending_a_session_disposes_its_services()
    {
        var other = await Database.BeginSessionAsync();
        var marker = other.Services.GetRequiredService<SessionMarker>();

        await other.DisposeAsync();

        Assert.True(marker.Disposed);
    }

    [Fact]
    public void The_host_session_is_one_database_for_the_run()
    {
        var first = ProbeDatabase.Server.HostSession();

        Assert.Same(first, ProbeDatabase.Server.HostSession());
        Assert.NotEqual(Session.DatabaseName, first.DatabaseName);
    }

    [Fact]
    public void The_banner_names_the_assembly_and_the_provider()
    {
        Assert.Equal(
            "[Crucible.Common.Testing.Tests] database provider: PostgreSQL (postgres:16-alpine, real migrations)",
            PostgresTestDatabase<ProbeDbContext>.Banner("Crucible.Common.Testing.Tests"));
    }
}

public class DatabaseRegistrationTests
{
    [Fact]
    public void A_pooled_registration_is_replaced_whole_so_a_validating_host_still_builds()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<ProbeDbContext>(options => options.UseNpgsql("Host=nowhere.test"));
        services.AddDbContextPool<ProbeDbContext>(options => options.UseNpgsql("Host=nowhere.test"));

        services.AddTestDatabase<ProbeDbContext>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.Null(provider.GetService<IDbContextFactory<ProbeDbContext>>());
    }
}
