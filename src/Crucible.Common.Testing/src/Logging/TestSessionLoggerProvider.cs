// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Crucible.Common.Testing;

/// <summary>
/// Sends each host log line to the output of the test whose request wrote it, and the lines no test owns
/// to the host's destination (<see cref="TestSessions"/>).
/// </summary>
/// <remarks>
/// The test is found from the request's <see cref="TestSessions.HeaderName"/> header, through
/// <see cref="IHttpContextAccessor"/>, which a hub's methods and its <c>OnDisconnectedAsync</c> see as
/// well. Filtering stays the application's: the <c>Logging</c> configuration applies to this provider as
/// to any other (alias <c>TestSession</c>).
/// </remarks>
[ProviderAlias("TestSession")]
internal sealed class TestSessionLoggerProvider(TestSessions sessions, IHttpContextAccessor accessor) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        new LineLogger(categoryName, line =>
            sessions.Write(TestSessions.TryGetId(accessor.HttpContext, out var id) ? id : null, line));

    public void Dispose()
    {
    }
}

/// <summary>Sends every log line to one test's output: for a service provider built inside a test.</summary>
[ProviderAlias("TestOutput")]
internal sealed class TestOutputLoggerProvider(ITestOutputHelper output) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        new LineLogger(categoryName, line =>
        {
            try
            {
                output.WriteLine(line);
            }
            catch (InvalidOperationException)
            {
                // The test has ended; nothing owns the line any more.
            }
        });

    public void Dispose()
    {
    }
}

/// <summary>Formats an entry the way the console provider's simple format does, on one write.</summary>
internal sealed class LineLogger(string category, Action<string> write) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);

        var line = new StringBuilder()
            .Append(Level(logLevel)).Append(": ").Append(category).Append('[').Append(eventId.Id).Append("] ")
            .Append(formatter(state, exception));

        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        write(line.ToString());
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => level.ToString()
    };
}
