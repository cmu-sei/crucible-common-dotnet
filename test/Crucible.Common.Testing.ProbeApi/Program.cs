// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Crucible.Common.Testing.ProbeApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ProbeDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Probe") ?? "Host=probe.invalid"));

// Two named schemes, as the Crucible APIs have: the token scheme a test replaces, and one that stays.
builder.Services
    .AddAuthentication("Bearer")
    .AddScheme<AuthenticationSchemeOptions, RefusingHandler>("Bearer", null)
    .AddScheme<AuthenticationSchemeOptions, RefusingHandler>("ApiKey", null);
builder.Services.AddAuthorization();

builder.Services.AddSignalR();
builder.Services.AddSingleton<ProbeGates>();
builder.Services.AddSingleton<ProbeHubLog>();
builder.Services.AddHostedService<ProbeHostedService>();
builder.Services.AddHttpClient("upstream", client => client.BaseAddress = new Uri("http://upstream.invalid/"));

var app = builder.Build();

// What a Crucible API's InitializeDatabase does: resolve the context outside any request while the host
// starts.
using (var scope = app.Services.CreateScope())
{
    ProbeStartup.Started(
        app.Configuration["Probe:HostId"] ?? "",
        await scope.ServiceProvider.GetRequiredService<ProbeDbContext>().Items.CountAsync());
}

app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsync(ex.Message);
    }
});

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/items/{id:guid}", async (Guid id, ProbeDbContext db) =>
    await db.Items.FindAsync(id) is { } item ? Results.Ok(item) : Results.NotFound());

app.MapPost("/items", async (Item item, ProbeDbContext db) =>
{
    db.Items.Add(item);
    await db.SaveChangesAsync();

    return Results.Created($"/items/{item.Id}", item);
});

app.MapGet("/whoami", [Authorize] (ClaimsPrincipal user) =>
    user.Claims.Select(x => new ProbeClaim(x.Type, x.Value, x.ValueType)).ToList());

app.MapGet("/whoami/api-key", [Authorize(AuthenticationSchemes = "ApiKey")] () => "authenticated");

// Holds the request open until a test releases its gate, then reads the test's database.
app.MapGet("/hold/{gate}", async (string gate, ProbeGates gates, ProbeDbContext db, CancellationToken ct) =>
{
    var held = gates.For(gate);
    held.Entered();
    await held.Released.WaitAsync(ct);

    return await db.Items.CountAsync(ct);
});

app.MapGet("/log", (string message, ILogger<ProbeLog> logger) =>
{
    logger.LogInformation("probe says {Message}", message);

    return Results.Ok();
});

// Resolves the context the way background work would: off the request, with nothing flowed.
app.MapGet("/outside", async (IServiceScopeFactory scopes) =>
{
    Task<string> work;

    // Suppressed only while the work is queued: the flow control must be undone on the thread that took it.
    using (ExecutionContext.SuppressFlow())
    {
        work = Task.Run(Resolve);
    }

    return await work;

    string Resolve()
    {
        try
        {
            using var scope = scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

            return "resolved";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }
});

app.MapGet("/outbound", async (IHttpClientFactory clients) =>
    await clients.CreateClient("upstream").GetStringAsync("ping"));

app.MapPost("/broadcast/{group}", async (string group, IHubContext<ProbeHub> hub) =>
{
    await hub.Clients.Group(group).SendAsync("Broadcast", group);

    return Results.Ok();
});

app.MapHub<ProbeHub>("/hub");

await app.RunAsync();

/// <summary>The probe's entry point, for <c>WebApplicationFactory</c>.</summary>
public partial class Program;

namespace Crucible.Common.Testing.ProbeApi
{
    /// <summary>
    /// What the startup code saw: the harness tests' view of <c>Program.Main</c>, per host, since test
    /// classes running in parallel build hosts of their own. A host is named by its <c>Probe:HostId</c>
    /// setting.
    /// </summary>
    public static class ProbeStartup
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Builds, int Items)> _hosts = new();

        /// <summary>How many times a host named <paramref name="hostId"/> ran <c>Program.Main</c>'s startup code.</summary>
        public static int Builds(string hostId) => _hosts.TryGetValue(hostId, out var host) ? host.Builds : 0;

        /// <summary>The items that host's startup code counted, or -1 if it never ran.</summary>
        public static int ItemsAtStartup(string hostId) => _hosts.TryGetValue(hostId, out var host) ? host.Items : -1;

        internal static void Started(string hostId, int items) =>
            _hosts.AddOrUpdate(hostId, (1, items), (_, host) => (host.Builds + 1, items));
    }

    public sealed record ProbeClaim(string Type, string Value, string ValueType);

    /// <summary>The log category of <c>/log</c>.</summary>
    public sealed class ProbeLog;

    /// <summary>The gates of <c>/hold</c>, one per name a test chooses.</summary>
    public sealed class ProbeGates
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProbeGate> _gates = new();

        public ProbeGate For(string name) => _gates.GetOrAdd(name, _ => new ProbeGate());
    }

    /// <summary>Holds <c>/hold</c> requests until a test releases them.</summary>
    public sealed class ProbeGate
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public Task Released => _released.Task;

        public int Waiting => Volatile.Read(ref _entered);

        public void Entered() => Interlocked.Increment(ref _entered);

        public void Release() => _released.TrySetResult();
    }

    /// <summary>What each hub disconnect saw of its test's database, by the connection's test session.</summary>
    public sealed class ProbeHubLog
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _disconnects = new();

        public string? DisconnectOf(string session) => _disconnects.TryGetValue(session, out var outcome) ? outcome : null;

        public void Record(string session, string outcome) => _disconnects[session] = outcome;
    }

    /// <summary>
    /// A hub whose disconnect outlasts the client's <c>DisposeAsync</c> and reads the database, as the
    /// Crucible hubs' presence cleanup does.
    /// </summary>
    public sealed class ProbeHub(ProbeDbContext db, ProbeHubLog log, ILogger<ProbeHub> logger) : Hub
    {
        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200));

            var session = Context.GetHttpContext()?.Request.Headers["X-Test-Session"].ToString() ?? string.Empty;

            try
            {
                var count = await db.Items.CountAsync();
                logger.LogInformation("disconnected with {Count} items", count);
                log.Record(session, $"items: {count}");
            }
            catch (Exception ex)
            {
                log.Record(session, $"failed: {ex.Message}");
            }

            await base.OnDisconnectedAsync(exception);
        }
    }

    /// <summary>A hosted service a test host must not run.</summary>
    public sealed class ProbeHostedService : BackgroundService
    {
        public static bool Ran { get; private set; }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Ran = true;

            return Task.CompletedTask;
        }
    }

    /// <summary>The application's own handler: never authenticates anyone.</summary>
    public sealed class RefusingHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }
}
