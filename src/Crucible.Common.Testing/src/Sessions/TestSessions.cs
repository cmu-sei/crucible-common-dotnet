// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace Crucible.Common.Testing;

/// <summary>
/// The tests a host is serving: for each test session, its database, its output and the requests it
/// still has running on the server.
/// </summary>
/// <remarks>
/// <para>
/// One host serves many tests, each with its own database. A test opens a session under an id
/// (<see cref="Open{TContext}"/>) and sends that id as <see cref="HeaderName"/> on every request, which is
/// how a request resolves the test's database (<see cref="Resolve{TContext}"/>) and how the host's log
/// lines reach the test's output.
/// </para>
/// <para>
/// A header rather than an <c>AsyncLocal</c>: a lookup that misses then fails loudly and names the request
/// it could not route, where an ambient value that did not flow would silently resolve another test's
/// database.
/// </para>
/// <para>
/// The application's factory owns one instance and registers it with
/// <see cref="TestSessionServiceCollectionExtensions.AddTestSessions"/>. A per-class factory owns its own,
/// so nothing is shared between hosts.
/// </para>
/// </remarks>
/// <param name="diagnostics">
/// Where host log lines that no test owns go (startup, background work, a line written after its test
/// ended): xunit's diagnostic messages, shown with <c>--xunit-diagnostics on</c>. An xunit fixture takes
/// one as a constructor parameter. Without one, those lines go to the console.
/// </param>
public sealed class TestSessions(IMessageSink? diagnostics = null)
{
    /// <summary>The request header that names the test session a request belongs to.</summary>
    public const string HeaderName = "X-Test-Session";

    private readonly ConcurrentDictionary<Guid, Entry> _sessions = new();
    private readonly ConcurrentDictionary<Guid, int> _running = new();

    /// <summary>
    /// Registers a test's session: requests carrying <paramref name="id"/> resolve
    /// <paramref name="database"/>, and host log lines written for them go to <paramref name="output"/>.
    /// Dispose the lease when the test ends.
    /// </summary>
    public TestSessionLease Open<TContext>(Guid id, ITestDatabaseSession<TContext> database, ITestOutputHelper? output)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(database);

        if (!_sessions.TryAdd(id, new Entry(database, output)))
        {
            throw new InvalidOperationException($"Test session {id} is already open.");
        }

        return new TestSessionLease(this, id);
    }

    /// <summary>The requests sent under <paramref name="id"/> that the server is still running.</summary>
    public int Running(Guid id) => _running.TryGetValue(id, out int count) ? count : 0;

    /// <summary>
    /// Waits until the server has finished every request sent under <paramref name="id"/>, a hub
    /// connection's disconnect included, or fails the test after <see cref="Waits.Budget"/>.
    /// </summary>
    public Task WhenIdle(Guid id, CancellationToken ct) =>
        Waits.Until(() => Task.FromResult(Running(id) <= 0), $"the requests of test session {id} to finish", ct);

    /// <summary>The database of the test that made <paramref name="context"/>'s request.</summary>
    /// <exception cref="InvalidOperationException">
    /// There is no request, it names no session, or its session is no longer open. Each message says
    /// which.
    /// </exception>
    public ITestDatabaseSession<TContext> Resolve<TContext>(HttpContext? context) where TContext : DbContext
    {
        if (context is null)
        {
            throw new InvalidOperationException(
                $"A {typeof(TContext).Name} was resolved outside a request, where no {HeaderName} header " +
                "can say which test database to use. Resolve one from a request scope, or take a context " +
                "from DatabaseTestBase.NewContext.");
        }

        var value = context.Request.Headers[HeaderName].ToString();

        if (!Guid.TryParse(value, out var id))
        {
            throw new InvalidOperationException(
                $"{context.Request.Method} {context.Request.Path} carries no usable {HeaderName} " +
                $"header (found '{value}'). Send requests with a client from ApiTestBase, which sets it.");
        }

        if (!_sessions.TryGetValue(id, out var entry))
        {
            throw new InvalidOperationException(
                $"{HeaderName} '{id}' names no open test session, so the test that owns it has already " +
                "torn down. A request outlived the test that made it; await it before the test returns.");
        }

        return (ITestDatabaseSession<TContext>)entry.Database;
    }

    /// <summary>The session <paramref name="context"/>'s request names, when it names one.</summary>
    internal static bool TryGetId(HttpContext? context, out Guid id)
    {
        id = default;

        return context is not null && Guid.TryParse(context.Request.Headers[HeaderName].ToString(), out id);
    }

    internal void RequestStarted(Guid id) => _running.AddOrUpdate(id, 1, (_, count) => count + 1);

    internal void RequestFinished(Guid id)
    {
        int count = _running.AddOrUpdate(id, 0, (_, running) => running - 1);

        // A request that outlived its session's close must not leave a count behind for the run.
        if (count <= 0 && !_sessions.ContainsKey(id))
        {
            _running.TryRemove(new KeyValuePair<Guid, int>(id, count));
        }
    }

    /// <summary>
    /// Writes <paramref name="line"/> to the output of session <paramref name="id"/>, or to the host's
    /// destination when the session is not open, has no output, or its test has already ended.
    /// </summary>
    internal void Write(Guid? id, string line)
    {
        if (id is { } session && _sessions.TryGetValue(session, out var entry) && entry.Output is { } output)
        {
            try
            {
                output.WriteLine(line);
                return;
            }
            catch (InvalidOperationException)
            {
                // The test has ended ("There is no currently active test"): a line after it still reaches
                // the host's destination below, rather than throwing into the application's logging.
            }
        }

        WriteToHost(id is { } owner ? $"[{HeaderName} {owner}] {line}" : line);
    }

    /// <summary>Writes a line no test owns to the diagnostic messages, or to the console without them.</summary>
    internal void WriteToHost(string line)
    {
        if (diagnostics is not null)
        {
            diagnostics.OnMessage(new DiagnosticMessage(line));
        }
        else
        {
            Console.WriteLine(line);
        }
    }

    internal void Close(Guid id)
    {
        _sessions.TryRemove(id, out _);
        _running.TryRemove(id, out _);
    }

    private sealed record Entry(object Database, ITestOutputHelper? Output);
}

/// <summary>
/// A test's open session in <see cref="TestSessions"/>. Disposing it waits for the session's requests to
/// finish, then closes the session; dispose it before the test's database is dropped.
/// </summary>
public sealed class TestSessionLease : IAsyncDisposable
{
    private readonly TestSessions _sessions;
    private int _disposed;

    internal TestSessionLease(TestSessions sessions, Guid id)
    {
        _sessions = sessions;
        Id = id;
    }

    /// <summary>The session's id, the value of its <see cref="TestSessions.HeaderName"/> header.</summary>
    public Guid Id { get; }

    /// <summary>
    /// Waits until the server has finished every request of the session (a hub connection's
    /// <c>OnDisconnectedAsync</c> included), then closes it: a later request fails naming the session, and
    /// a later log line for it goes to the host's destination rather than the ended test's output.
    /// </summary>
    /// <remarks>
    /// In that order: released first, a session would name no database while the server was still running
    /// a request for it, and the request would fail in the host's log.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            // Not the test's token: a test that was cancelled or timed out still has requests running,
            // and its database must outlast them. Waits.Until's budget bounds the wait.
            await _sessions.WhenIdle(Id, CancellationToken.None);
        }
        finally
        {
            _sessions.Close(Id);
        }
    }
}
