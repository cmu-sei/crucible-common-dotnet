// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Crucible.Common.Testing.ProbeApi;

/// <summary>The probe's one table, with a unique index the isolation tests rely on.</summary>
public class ProbeDbContext(DbContextOptions<ProbeDbContext> options) : DbContext(options)
{
    /// <summary>
    /// The services the context was made to resolve from, as an <c>EventPublishingDbContext</c> has: what
    /// the harness tests check a context was given.
    /// </summary>
    public IServiceProvider? ServiceProvider { get; set; }

    public DbSet<Item> Items => Set<Item>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Item>(item =>
        {
            item.HasKey(x => x.Id);
            item.Property(x => x.Name).IsRequired();
            item.HasIndex(x => x.Name).IsUnique();
        });
    }
}

public sealed class Item
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>For <c>dotnet ef migrations add</c>, which never connects.</summary>
public sealed class ProbeDesignTimeFactory : IDesignTimeDbContextFactory<ProbeDbContext>
{
    public ProbeDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ProbeDbContext>().UseNpgsql("Host=localhost").Options);
}
