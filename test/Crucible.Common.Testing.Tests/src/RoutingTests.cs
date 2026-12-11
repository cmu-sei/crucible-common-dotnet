// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using System.Net.Http.Json;
using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;

namespace Crucible.Common.Testing.Tests;

public class RoutingTests(ProbeDatabase database, ProbeAppFactory factory) : ProbeTestBase(database, factory)
{
    [Fact]
    public async Task A_request_reaches_the_database_of_the_test_that_sent_it()
    {
        var item = new Item { Id = Guid.NewGuid(), Name = "routed" };
        await Seed(item);

        var read = await ReadAsync<Item>(await Client().GetAsync($"/items/{item.Id}", Ct));

        Assert.Equal("routed", read.Name);
    }

    [Fact]
    public async Task A_write_through_a_request_lands_in_the_test_database()
    {
        var item = new Item { Id = Guid.NewGuid(), Name = "written" };

        await AssertStatus(HttpStatusCode.Created, await Client().PostAsJsonAsync("/items", item, Ct));

        Assert.Equal("written", (await ReadBack(db => db.Items.FindAsync([item.Id], Ct).AsTask()))!.Name);
    }

    [Fact]
    public async Task A_request_without_a_session_fails_naming_the_header()
    {
        using var client = Factory.CreateClient();

        var response = await client.GetAsync($"/items/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains($"carries no usable {TestSessions.HeaderName} header", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_request_for_a_session_that_is_not_open_fails_naming_it()
    {
        using var client = Factory.CreateClient();
        var closed = Guid.NewGuid();
        client.DefaultRequestHeaders.Add(TestSessions.HeaderName, closed.ToString());

        var response = await client.GetAsync($"/items/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains($"'{closed}' names no open test session", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Startup_resolves_the_context_from_the_host_session()
    {
        await AssertStatus(HttpStatusCode.NotFound, await Client().GetAsync($"/items/{Guid.NewGuid()}", Ct));

        Assert.Equal(0, ProbeStartup.ItemsAtStartup(Factory.HostId));
    }

    [Fact]
    public async Task Once_the_host_has_started_a_resolution_outside_a_request_fails_loudly()
    {
        var outcome = await (await Client().GetAsync("/outside", Ct)).Content.ReadAsStringAsync(Ct);

        Assert.True(Factory.HasStarted);
        Assert.Contains("was resolved outside a request", outcome);
    }
}
