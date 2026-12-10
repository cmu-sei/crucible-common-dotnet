// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;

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
    public async Task Tests_asking_for_their_first_client_at_once_share_one_host()
    {
        await using var fresh = new ProbeAppFactory(new RecordingSink());
        var before = ProbeStartup.Builds;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fresh.CreateClient().Dispose(), Ct)));

        Assert.Equal(before + 1, ProbeStartup.Builds);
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
}
