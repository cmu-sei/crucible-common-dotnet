// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Crucible.Common.Testing;

/// <summary>
/// The core of the application's <c>DatabaseTestBase</c>: each test gets its own isolated database from
/// the run-wide fixture.
/// </summary>
/// <remarks>
/// The application's <c>DatabaseTestBase(DatabaseFixture fixture)</c> derives from this and adds what
/// is its own: the <c>Fixture</c> property, and <c>Mediator</c> where its entity events go to a
/// substituted mediator in <see cref="ITestDatabaseSession{TContext}.Services"/>. Tests derive from that
/// one, never from this class directly.
/// </remarks>
public abstract class DatabaseTestBase<TContext>(ITestDatabaseSessionSource<TContext> sessions) : IAsyncLifetime
    where TContext : DbContext
{
    /// <summary>The test's own database, set in <see cref="InitializeAsync"/>.</summary>
    protected ITestDatabaseSession<TContext> Session { get; private set; } = null!;

    /// <summary>
    /// The running test's cancellation token. Passing it to awaited calls is what lets the runner cancel
    /// a test that hangs: a query blocked on a PostgreSQL lock would otherwise hold the run open.
    /// xUnit1051 enforces it in test methods.
    /// </summary>
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The context under test. Created once per test over a database no other test can see.</summary>
    protected TContext Db { get; private set; } = null!;

    /// <summary>
    /// Creates an additional context over the same database, for re-reading through a cold change
    /// tracker after a save.
    /// </summary>
    /// <remarks>
    /// The caller owns it: scope it with <c>await using</c>, or hand it to something that disposes it. An
    /// undisposed context keeps its pooled connection checked out for the rest of the run, and one
    /// PostgreSQL server serves the whole suite.
    /// </remarks>
    protected TContext NewContext() => Session.CreateContext();

    /// <summary>
    /// Runs <paramref name="query"/> on a fresh <see cref="NewContext"/> and disposes it: a cold re-read in
    /// one expression, <c>var stored = await ReadBack(db =&gt; db.Views.SingleAsync(x =&gt; x.Id == id, Ct));</c>.
    /// </summary>
    /// <remarks>
    /// The disposing form of <c>NewContext().Views.SingleAsync(...)</c>, which leaves the context and its
    /// pooled connection checked out for the rest of the run. Use <c>await using var db = NewContext();</c>
    /// where a test reads several things from one context.
    /// </remarks>
    protected async Task<T> ReadBack<T>(Func<TContext, Task<T>> query)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var context = NewContext();

        return await query(context);
    }

    /// <summary>Adds entities and saves. Returns nothing, so a test keeps using the references it holds.</summary>
    protected async Task Seed(params object[] entities)
    {
        Db.AddRange(entities);
        await Db.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Polls until <paramref name="condition"/> holds, or fails the test naming <paramref name="what"/>.
    /// A last resort; see <see cref="Waits.Until(Func{Task{bool}}, string, CancellationToken)"/>.
    /// </summary>
    protected static Task WaitUntil(Func<Task<bool>> condition, string what) => Waits.Until(condition, what, Ct);

    /// <summary>Begins the test's database session and its <see cref="Db"/>.</summary>
    public virtual async ValueTask InitializeAsync()
    {
        Session = await sessions.BeginSessionAsync();
        Db = NewContext();
    }

    /// <summary>Disposes <see cref="Db"/> and drops the test's database.</summary>
    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        try
        {
            if (Db is not null)
            {
                await Db.DisposeAsync();
            }
        }
        finally
        {
            if (Session is not null)
            {
                await Session.DisposeAsync();
            }
        }
    }
}
