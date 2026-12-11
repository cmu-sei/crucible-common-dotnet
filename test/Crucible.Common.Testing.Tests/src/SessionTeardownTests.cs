// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Crucible.Common.Testing.Tests;

public class SessionTeardownTests(ProbeDatabase database, ProbeAppFactory factory) : ProbeTestBase(database, factory)
{
    [Fact]
    public async Task A_request_is_counted_under_its_session_while_the_server_runs_it()
    {
        var (gate, path) = Gate();

        var request = Client().GetAsync(path, Ct);
        await WaitUntil(() => Task.FromResult(gate.Waiting == 1), "the request to reach the server");

        Assert.Equal(1, Factory.Sessions.Running(Guid.Parse(SessionId)));

        gate.Release();
        await request;
        await Factory.Sessions.WhenIdle(Guid.Parse(SessionId), Ct);

        Assert.Equal(0, Factory.Sessions.Running(Guid.Parse(SessionId)));
    }

    [Fact]
    public async Task Closing_a_session_waits_for_its_requests_and_they_still_reach_its_database()
    {
        var (gate, path) = Gate();
        var session = Guid.NewGuid();
        using var client = ClientUnder(session);
        var lease = Factory.Sessions.Open(session, Session, output: null);
        await Seed(new Item { Id = Guid.NewGuid(), Name = "still here" });

        var request = client.GetAsync(path, Ct);
        await WaitUntil(() => Task.FromResult(gate.Waiting == 1), "the request to reach the server");

        var closing = lease.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        Assert.False(closing.IsCompleted);

        gate.Release();
        var response = await request;
        await closing;

        Assert.Equal("1", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Waiting_for_a_busy_session_stops_when_cancelled_and_leaves_it_open()
    {
        var (gate, path) = Gate();
        var session = Guid.Parse(SessionId);

        var request = Client().GetAsync(path, Ct);
        await WaitUntil(() => Task.FromResult(gate.Waiting == 1), "the request to reach the server");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Factory.Sessions.WhenIdle(session, new CancellationToken(canceled: true)));
        Assert.Equal(1, Factory.Sessions.Running(session));

        gate.Release();
        await AssertStatus(System.Net.HttpStatusCode.OK, await request);
    }

    [Fact]
    public async Task A_closed_session_routes_no_more_requests()
    {
        var session = Guid.NewGuid();
        using var client = ClientUnder(session);
        var lease = Factory.Sessions.Open(session, Session, output: null);

        await lease.DisposeAsync();
        var response = await client.GetAsync($"/items/{Guid.NewGuid()}", Ct);

        Assert.Contains("names no open test session", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task An_open_hub_connection_is_counted_under_the_test_session()
    {
        var hub = HubConnectionFor("/hub");

        await hub.StartAsync(Ct);

        Assert.Equal(1, Factory.Sessions.Running(Guid.Parse(SessionId)));
    }

    [Fact]
    public async Task A_configured_hub_connection_gets_the_configuration_and_is_counted_like_any_other()
    {
        var timeout = TimeSpan.FromSeconds(97);

        var hub = HubConnectionFor("/hub", builder => builder.WithServerTimeout(timeout));
        await hub.StartAsync(Ct);

        Assert.Equal(timeout, hub.ServerTimeout);
        Assert.Equal(1, Factory.Sessions.Running(Guid.Parse(SessionId)));
    }

    [Fact]
    public async Task A_hub_disconnect_that_outlasts_the_client_still_reads_the_test_database()
    {
        var hub = HubConnectionFor("/hub");
        await hub.StartAsync(Ct);
        await Seed(new Item { Id = Guid.NewGuid(), Name = "seen at disconnect" });

        await hub.DisposeAsync();
        await Factory.Sessions.WhenIdle(Guid.Parse(SessionId), Ct);

        Assert.Equal("items: 1", Factory.Services.GetRequiredService<ProbeHubLog>().DisconnectOf(SessionId));
    }

    /// <summary>A gate of this test's own, and the <c>/hold</c> path that waits on it.</summary>
    private (ProbeGate Gate, string Path) Gate()
    {
        var name = Guid.NewGuid().ToString();

        return (Factory.Services.GetRequiredService<ProbeGates>().For(name), $"/hold/{name}");
    }

    /// <summary>A client naming <paramref name="session"/> rather than this test's own session.</summary>
    private HttpClient ClientUnder(Guid session)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestSessions.HeaderName, session.ToString());

        return client;
    }
}
