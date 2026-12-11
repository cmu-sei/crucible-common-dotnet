// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.AspNetCore.SignalR;

namespace Crucible.Common.Testing.Tests;

public class FactoryTests(ProbeDatabase database, ProbeAppFactory factory) : ProbeTestBase(database, factory)
{
    [Fact]
    public async Task The_host_runs_none_of_the_application_hosted_services()
    {
        await AssertStatus(HttpStatusCode.NotFound, await Client().GetAsync($"/items/{Guid.NewGuid()}", Ct));

        Assert.False(ProbeHostedService.Ran);
    }

    [Fact]
    public async Task A_named_client_keeps_its_base_address_and_reaches_the_outbound_stub()
    {
        Factory.OutboundHttp.RespondJson("http://upstream.test/ping", "pong");

        var body = await (await Client().GetAsync("/outbound", Ct)).Content.ReadAsStringAsync(Ct);

        Assert.Equal("\"pong\"", body);
        Assert.Contains(Factory.OutboundHttp.Sent, x => x.Uri == "http://upstream.test/ping");
    }

    [Fact]
    public async Task What_the_application_broadcasts_is_recorded_per_group()
    {
        var group = Guid.NewGuid().ToString();

        await AssertStatus(HttpStatusCode.OK, await Client().PostAsync($"/broadcast/{group}", null, Ct));

        var broadcast = Assert.Single(Factory.Hub<ProbeHub>().ToGroup(group));
        Assert.Equal("Broadcast", broadcast.Method);
        Assert.Equal(group, broadcast.Argument);
    }

    [Fact]
    public async Task A_factory_made_by_WithWebHostBuilder_is_refused_rather_than_handed_the_one_host()
    {
        await using var fresh = new ProbeAppFactory(new RecordingSink());
        var derived = fresh.WithWebHostBuilder(_ => { });

        var error = Assert.Throws<NotSupportedException>(() => derived.CreateClient());

        Assert.Contains("Derive a factory that overrides ConfigureWebHost", error.Message);
        Assert.Equal(0, ProbeStartup.Builds(fresh.HostId));
    }

    [Fact]
    public async Task Tests_asking_for_their_first_client_at_once_share_one_host()
    {
        await using var fresh = new ProbeAppFactory(new RecordingSink());

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fresh.CreateClient().Dispose(), Ct)));

        Assert.Equal(1, ProbeStartup.Builds(fresh.HostId));
        Assert.True(fresh.HasStarted);
    }
}

/// <summary>The outbound HTTP stub on its own, over a plain <c>HttpClient</c>.</summary>
public class StubHttpMessageHandlerTests
{
    [Fact]
    public async Task A_stalled_route_answers_once_its_task_completes()
    {
        var release = new TaskCompletionSource();
        var handler = new StubHttpMessageHandler().Stalls("slow", release.Task, """{"data":1}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://stub.test/") };

        var ct = TestContext.Current.CancellationToken;
        var pending = client.GetStringAsync("slow", ct);
        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        Assert.False(pending.IsCompleted);

        release.SetResult();

        Assert.Equal("""{"data":1}""", await pending);
    }

    [Fact]
    public async Task An_arranged_uri_matches_however_its_escapes_are_spelled()
    {
        var handler = new StubHttpMessageHandler().RespondJson("http://STUB.test/a%20file?q=1%2C2", new { ok = true });
        using var client = new HttpClient(handler);

        var response = await client.GetAsync("http://stub.test/a%20file?q=1%2C2", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_responder_answers_what_the_url_table_and_route_rules_leave_and_null_passes_it_on()
    {
        var handler = new StubHttpMessageHandler()
            .Answers("ruled", new { by = "rule" })
            .AnswersWith(request => request.RequestUri!.Query == "?skip=1" ? null : new HttpResponseMessage(HttpStatusCode.Accepted))
            .AnswersWith(_ => new HttpResponseMessage(HttpStatusCode.Conflict))
            .RefusesUnmatched();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://stub.test/") };
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("""{"by":"rule"}""", await client.GetStringAsync("ruled", ct));
        Assert.Equal(HttpStatusCode.Accepted, (await client.GetAsync("anything", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("anything?skip=1", ct)).StatusCode);
        Assert.Equal(3, handler.Sent.Count);
    }

    [Fact]
    public async Task A_second_request_waits_for_the_responder_the_first_is_in()
    {
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var running = 0;
        var overlapped = false;
        var handler = new StubHttpMessageHandler().AnswersWith(_ =>
        {
            if (Interlocked.Increment(ref running) > 1)
            {
                overlapped = true;
            }

            inside.Set();
            release.Wait(TestContext.Current.CancellationToken);   // until the test lets go, however long it takes
            Interlocked.Decrement(ref running);

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://stub.test/") };
        var ct = TestContext.Current.CancellationToken;

        var first = Task.Run(() => client.GetAsync("first", ct), ct);
        inside.Wait(ct);
        var second = Task.Run(() => client.GetAsync("second", ct), ct);

        try
        {
            // Queued behind the first, or, were there no turn-taking, inside the responder alongside it.
            await Waits.Until(() => Task.FromResult(handler.WaitingForResponder == 1 || overlapped), "the second request to arrive", ct);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(first, second);
        Assert.False(overlapped);
    }

    [Fact]
    public async Task A_request_cancelled_while_it_waits_for_a_responder_never_reaches_one()
    {
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var handler = new StubHttpMessageHandler().AnswersWith(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                inside.Set();
                release.Wait(TestContext.Current.CancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://stub.test/") };
        var ct = TestContext.Current.CancellationToken;

        var first = Task.Run(() => client.GetAsync("first", ct), ct);
        inside.Wait(ct);

        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var second = Task.Run(() => client.GetAsync("second", cancel.Token), ct);

            // Cancelled once it is waiting, not before it gets there.
            await Waits.Until(() => Task.FromResult(handler.WaitingForResponder == 1), "the second request to queue", ct);
            await cancel.CancelAsync();

            // While the first still holds the turn, so only the wait itself can end this one. Bounded, so a
            // wait that ignores the token fails with a timeout rather than hanging the run.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void The_client_factory_records_the_names_asked_for_in_order()
    {
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler());

        using var first = factory.CreateClient("secure");
        using var second = factory.CreateClient("insecure");

        Assert.Equal(["secure", "insecure"], factory.Names);
    }
}

/// <summary>The hub harness on its own.</summary>
public class HubHarnessTests
{
    [Fact]
    public async Task Every_send_to_a_group_is_read_back_in_order()
    {
        var harness = new HubHarness();
        var group = harness.Clients.Group("project");
        var ct = TestContext.Current.CancellationToken;

        await group.SendAsync("Changed", 1, ct);
        await group.SendAsync("Other", 9, ct);
        await group.SendAsync("Changed", 2, ct);

        Assert.Equal([1, 2], HubHarness.AllSent<int>(harness.Group("project"), "Changed"));
        Assert.Empty(HubHarness.AllSent<int>(harness.Group("elsewhere"), "Changed"));
    }
}

/// <summary>The hub recorder on its own.</summary>
public class HubRecorderTests
{
    [Fact]
    public async Task A_groups_send_naming_a_failing_group_delivers_to_none_of_them()
    {
        var recorder = new HubRecorder<ProbeHub>();
        recorder.FailsFor("b", new InvalidOperationException("b is down"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => recorder.Clients.Groups(["a", "b", "c"]).SendAsync("Changed", 1, TestContext.Current.CancellationToken));

        Assert.Empty(recorder.ToGroup("a"));
        Assert.Empty(recorder.ToGroup("c"));
        Assert.Empty(recorder.ToGroups("a", "b", "c"));
        Assert.Empty(recorder.Calls);
    }
}
