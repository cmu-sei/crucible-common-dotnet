// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Crucible.Common.Testing;

/// <summary>
/// Counts each test session's requests still running on the server, in front of the application's whole
/// pipeline, so the session's teardown can wait for them (<see cref="TestSessions.WhenIdle"/>).
/// </summary>
/// <remarks>
/// A hub connection is one request that lasts as long as the socket. Its client's <c>DisposeAsync</c>
/// returns once the socket is closed, while the server goes on to run <c>OnDisconnectedAsync</c> on a hub
/// whose context is resolved for the test's session. Closed first, that session names no database and the
/// disconnect fails in the host's log. The count starts when the request enters the pipeline, before the
/// client can see a response or a handshake, and ends when the pipeline (the hub's disconnect and the
/// connection's disposal included) has returned.
/// </remarks>
internal sealed class SessionRequestCounter(TestSessions sessions) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, pipeline) =>
        {
            if (!TestSessions.TryGetId(context, out var session))
            {
                await pipeline(context);
                return;
            }

            sessions.RequestStarted(session);

            try
            {
                await pipeline(context);
            }
            finally
            {
                sessions.RequestFinished(session);
            }
        });

        next(app);
    };
}
