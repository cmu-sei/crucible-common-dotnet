// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Concurrent;
using Xunit.Sdk;

namespace Crucible.Common.Tests.Testing.Support;

/// <summary>A test output that keeps its lines, and can be made to act as one whose test has ended.</summary>
public sealed class RecordingOutput : ITestOutputHelper
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    /// <summary>Throws as xunit's output does once its test has ended.</summary>
    public bool Ended { get; set; }

    public string Output => string.Join(Environment.NewLine, _lines);

    public void Write(string message) => WriteLine(message);

    public void Write(string format, params object[] args) => WriteLine(string.Format(format, args));

    public void WriteLine(string message)
    {
        if (Ended)
        {
            throw new InvalidOperationException("There is no currently active test.");
        }

        _lines.Enqueue(message);
    }

    public void WriteLine(string format, params object[] args) => WriteLine(string.Format(format, args));
}

/// <summary>A diagnostic message sink that keeps the messages it was sent.</summary>
public sealed class RecordingSink : IMessageSink
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyList<string> Messages => [.. _messages];

    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is IDiagnosticMessage diagnostic)
        {
            _messages.Enqueue(diagnostic.Message);
        }

        return true;
    }
}
