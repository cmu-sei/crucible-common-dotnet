// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Crucible.Common.Testing;

/// <summary>
/// What <see cref="ApiTestBase{TContext}"/> needs from the application's factory. A
/// <see cref="CrucibleApiFactory{TEntryPoint}"/> satisfies it; so does any <c>WebApplicationFactory&lt;T&gt;</c>
/// that adds a <see cref="Sessions"/> property, since <c>CreateClient()</c> and <c>Server</c> are its own.
/// </summary>
public interface ITestHttpHost
{
    /// <summary>A client over the in-process <c>TestServer</c>.</summary>
    HttpClient CreateClient();

    /// <summary>The in-process server, for hub connections over WebSockets.</summary>
    TestServer Server { get; }

    /// <summary>The tests the host is serving, registered in it with <c>AddTestSessions</c>.</summary>
    TestSessions Sessions { get; }
}

/// <summary>The JSON options responses are read with.</summary>
public static class TestJson
{
    /// <summary>
    /// Web defaults plus the string enum converter. Reading with it accepts enums as names and as
    /// numbers, so it reads what both the minimal-API and the MVC Crucible APIs write.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}

/// <summary>
/// The core of the application's <c>ApiTestBase</c>: tests that drive the application over HTTP, through
/// the real routes, the real middleware, the real claims transformer and the real handlers, over a
/// database no other test can see.
/// </summary>
/// <remarks>
/// <para>
/// One host serves the run (or the class, for a per-class factory) and each test owns one database. The
/// two are joined by a test session this class opens in the host's <see cref="TestSessions"/> and names
/// on every request its clients send (<see cref="TestSessions.HeaderName"/>). The host's log lines for
/// those requests go to this test's output.
/// </para>
/// <para>
/// A request runs in its own scope with its own context, so what a test reads through
/// <see cref="DatabaseTestBase{TContext}.Db"/> after acting comes from a change tracker that never saw the
/// write. Re-read through <see cref="DatabaseTestBase{TContext}.NewContext"/>.
/// </para>
/// <para>
/// The application's <c>ApiTestBase</c> derives from this and adds the actors (<c>Root</c>,
/// <c>RootClient</c>, <c>Actor()</c>, <c>Client(actor)</c>), which are app-specific.
/// </para>
/// </remarks>
public abstract class ApiTestBase<TContext>(ITestDatabaseSessionSource<TContext> sessions, ITestHttpHost host)
    : DatabaseTestBase<TContext>(sessions)
    where TContext : DbContext
{
    private readonly Dictionary<Guid, HttpClient> _clients = [];
    private readonly List<HubConnection> _hubConnections = [];
    private readonly Guid _sessionId = Guid.NewGuid();
    private HttpClient? _unauthenticated;
    private TestSessionLease? _lease;

    /// <summary>
    /// The value of this test's <see cref="TestSessions.HeaderName"/> header, which every client
    /// <see cref="ClientFor"/> builds sends: what a request or a hub connection the test builds by hand
    /// sends too, so the host resolves this test's database.
    /// </summary>
    protected string SessionId => _sessionId.ToString();

    /// <summary>
    /// A client acting as the user <paramref name="userId"/>, named <paramref name="name"/>. Cached, so
    /// repeated calls share one client and its headers. The user's permissions are whatever the rows the
    /// test seeded grant through the real claims transformer.
    /// </summary>
    protected HttpClient ClientFor(Guid userId, string? name)
    {
        if (!_clients.TryGetValue(userId, out var client))
        {
            client = CreateClient();
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, userId.ToString());

            if (name is not null)
            {
                client.DefaultRequestHeaders.Add(TestAuthHandler.NameHeader, name);
            }

            _clients.Add(userId, client);
        }

        return client;
    }

    /// <summary>A client carrying no identity, whose requests to an authorized route are answered with 401.</summary>
    protected HttpClient Client() => _unauthenticated ??= CreateClient();

    /// <summary>
    /// A hub connection to <paramref name="path"/> (relative to the server, query included) carrying this
    /// test's session and <paramref name="headers"/>. Not started. Teardown disposes it and waits for the
    /// server to finish its disconnect; dispose it earlier with <c>await using</c> where a test needs to.
    /// </summary>
    /// <remarks>
    /// WebSockets only, negotiation skipped: under long polling a hub call runs outside any request, where
    /// no session header can pick the test's database, and a negotiate request would spend a one-time
    /// ticket before the socket is opened.
    /// </remarks>
    protected HubConnection HubConnectionFor(string path, params (string Name, string Value)[] headers) =>
        HubConnectionFor(path, configure: _ => { }, headers);

    /// <summary>
    /// As <see cref="HubConnectionFor(string, ValueTuple{string, string}[])"/>, with <paramref name="configure"/>
    /// applied to the builder before the connection is built: for what the application's hubs need of a
    /// client, such as a JSON protocol that reads enums as strings.
    /// </summary>
    /// <remarks>
    /// A <c>WithUrl</c> call in <paramref name="configure"/> changes the endpoint and whatever connection
    /// options it sets. Leave <c>Transports</c>, <c>SkipNegotiation</c> and <c>WebSocketFactory</c> alone:
    /// they carry the session header and keep the connection on WebSockets.
    /// </remarks>
    protected HubConnection HubConnectionFor(
        string path,
        Action<IHubConnectionBuilder> configure,
        params (string Name, string Value)[] headers)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(configure);

        var server = host.Server;

        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, path), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    var client = server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        request.Headers[TestSessions.HeaderName] = SessionId;

                        foreach (var (name, value) in headers)
                        {
                            request.Headers[name] = value;
                        }
                    };

                    return await client.ConnectAsync(context.Uri, ct);
                };
            });

        configure(builder);

        var connection = builder.Build();

        _hubConnections.Add(connection);

        return connection;
    }

    /// <summary>
    /// Asserts <paramref name="response"/> succeeded and returns its body. The failure message carries the
    /// status and the body, which is where a 500's detail is.
    /// </summary>
    protected static Task<TValue> ReadAsync<TValue>(HttpResponseMessage response) =>
        ReadAsync<TValue>(response, TestJson.Options);

    /// <summary>
    /// As <see cref="ReadAsync{TValue}(HttpResponseMessage)"/>, reading with <paramref name="options"/>:
    /// for an application whose <c>AddJsonOptions</c> adds converters <see cref="TestJson.Options"/> lacks.
    /// The app's <c>ApiTestBase</c> keeps those options in one field and passes them, so every test reads
    /// as the application writes.
    /// </summary>
    protected static async Task<TValue> ReadAsync<TValue>(HttpResponseMessage response, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(options);

        if (!response.IsSuccessStatusCode)
        {
            Assert.Fail(
                $"Expected success from {Describe(response)}, got {(int)response.StatusCode} " +
                $"{response.StatusCode}: {await Body(response)}");
        }

        return (await response.Content.ReadFromJsonAsync<TValue>(options, Ct))!;
    }

    /// <summary>Asserts the response status, naming the body when it is not the expected one.</summary>
    protected static async Task AssertStatus(HttpStatusCode expected, HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.StatusCode != expected)
        {
            Assert.Fail(
                $"Expected {(int)expected} {expected} from {Describe(response)}, got " +
                $"{(int)response.StatusCode} {response.StatusCode}: {await Body(response)}");
        }
    }

    /// <summary>
    /// Asserts the response is a <c>ProblemDetails</c> with <paramref name="expected"/> as its status, the
    /// shape the application's exception middleware answers a handled exception with, and returns it. A
    /// 500's <c>Detail</c> is the exception message, which is what says which failure was reached.
    /// </summary>
    protected static async Task<ProblemDetails> AssertProblem(HttpStatusCode expected, HttpResponseMessage response)
    {
        await AssertStatus(expected, response);

        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        return (await response.Content.ReadFromJsonAsync<ProblemDetails>(TestJson.Options, Ct))!;
    }

    /// <summary>
    /// Asserts the response is the body an MVC <c>JsonExceptionFilter</c> answers an exception with: a
    /// <c>ProblemDetails</c> sent as <c>application/json</c> (a <c>JsonResult</c>, not
    /// <c>application/problem+json</c>), carrying <paramref name="expected"/> as its status, and returns it.
    /// A 500's <c>Detail</c> is the exception message, which is what says which throw was reached.
    /// </summary>
    protected static async Task<ProblemDetails> AssertJsonError(HttpStatusCode expected, HttpResponseMessage response)
    {
        var problem = await AssertJsonError<ProblemDetails>(expected, response);
        Assert.Equal((int)expected, problem.Status);

        return problem;
    }

    /// <summary>
    /// As <see cref="AssertJsonError(HttpStatusCode, HttpResponseMessage)"/>, for a filter that writes its own
    /// error type. The caller asserts its status member.
    /// </summary>
    protected static async Task<TError> AssertJsonError<TError>(HttpStatusCode expected, HttpResponseMessage response)
    {
        await AssertStatus(expected, response);

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        return (await response.Content.ReadFromJsonAsync<TError>(TestJson.Options, Ct))!;
    }

    private static string Describe(HttpResponseMessage response) =>
        $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}";

    private static async Task<string> Body(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);

        return string.IsNullOrWhiteSpace(body) ? "(empty body)" : body;
    }

    private HttpClient CreateClient()
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestSessions.HeaderName, SessionId);

        return client;
    }

    /// <summary>Begins the test's database and opens its session in the host.</summary>
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        _lease = host.Sessions.Open(_sessionId, Session, TestContext.Current.TestOutputHelper);
    }

    /// <summary>
    /// Disposes the test's clients and hub connections, waits for the server to finish every request of
    /// the session, closes it, and then drops the database.
    /// </summary>
    /// <remarks>
    /// In that order, so no request or hub disconnect runs against a database being dropped: a request that
    /// outlives its test fails naming the session it could not route instead.
    /// </remarks>
    public override async ValueTask DisposeAsync()
    {
        // Every step runs whatever an earlier one threw: a session left open would route a later
        // request to a database that is about to be dropped. The first failure is rethrown at the end.
        List<Exception> failures = [];

        try
        {
            foreach (var connection in _hubConnections)
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }

            foreach (var client in _clients.Values)
            {
                client.Dispose();
            }

            _unauthenticated?.Dispose();

            if (_lease is not null)
            {
                await _lease.DisposeAsync();
            }
        }
        finally
        {
            await base.DisposeAsync();
        }

        if (failures.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        }
    }
}
