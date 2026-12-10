// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Crucible.Common.Testing;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using NSubstitute;

namespace Crucible.Common.Testing.Tests;

public class LogRoutingTests(ProbeDatabase database, ProbeAppFactory factory) : ProbeTestBase(database, factory)
{
    [Fact]
    public async Task A_line_logged_during_a_request_reaches_the_output_of_the_test_that_sent_it()
    {
        var output = new RecordingOutput();
        var session = Guid.NewGuid();
        await using (Factory.Sessions.Open(session, Session, output))
        {
            using var client = Factory.CreateClient();
            client.DefaultRequestHeaders.Add(TestSessions.HeaderName, session.ToString());

            await AssertStatus(System.Net.HttpStatusCode.OK, await client.GetAsync("/log?message=routed-here", Ct));
        }

        Assert.Contains(output.Lines, x => x.Contains("probe says routed-here", StringComparison.Ordinal) && x.StartsWith("info: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_line_from_another_session_does_not_reach_this_output()
    {
        var output = new RecordingOutput();
        var session = Guid.NewGuid();
        await using var lease = Factory.Sessions.Open(session, Session, output);

        await AssertStatus(System.Net.HttpStatusCode.OK, await Client().GetAsync("/log?message=not-yours", Ct));

        Assert.DoesNotContain(output.Lines, x => x.Contains("not-yours", StringComparison.Ordinal));
    }

    [Fact]
    public void A_line_after_its_test_ended_goes_to_the_diagnostic_messages_tagged_with_the_session()
    {
        var sink = new RecordingSink();
        var sessions = new TestSessions(sink);
        var output = new RecordingOutput { Ended = true };
        var session = Guid.NewGuid();
        _ = sessions.Open(session, Session, output);

        LoggerProviderTests.Logger(sessions, LoggerProviderTests.RequestUnder(session)).LogInformation("late");

        Assert.Equal([$"[{TestSessions.HeaderName} {session}] info: probe[0] late"], sink.Messages);
    }
}

/// <summary>The logger provider and its registrations on their own: no host, no database.</summary>
public class LoggerProviderTests
{
    [Fact]
    public void A_line_outside_any_request_goes_to_the_diagnostic_messages()
    {
        var sink = new RecordingSink();
        var logger = Logger(new TestSessions(sink), httpContext: null);

        logger.LogWarning("startup {Thing}", "noise");

        Assert.Equal(["warn: probe[0] startup noise"], sink.Messages);
    }

    [Fact]
    public void A_line_for_a_session_that_is_not_open_goes_to_the_diagnostic_messages()
    {
        var sink = new RecordingSink();
        var session = Guid.NewGuid();

        Logger(new TestSessions(sink), RequestUnder(session)).LogError(new InvalidOperationException("boom"), "lost");

        var message = Assert.Single(sink.Messages);
        Assert.StartsWith($"[{TestSessions.HeaderName} {session}] fail: probe[0] lost", message);
        Assert.Contains("System.InvalidOperationException: boom", message);
    }

    [Fact]
    public void Registering_the_sessions_removes_the_application_logger_providers()
    {
        var services = new ServiceCollection().AddLogging(logging => logging.AddConsole());

        services.AddTestSessions(new TestSessions());

        using var provider = services.BuildServiceProvider();
        var providers = provider.GetServices<ILoggerProvider>().ToList();
        Assert.DoesNotContain(providers, x => x is ConsoleLoggerProvider);
        Assert.Single(providers);
    }

    [Fact]
    public void The_application_logger_providers_can_be_kept()
    {
        var services = new ServiceCollection().AddLogging(logging => logging.AddConsole());

        services.AddTestSessions(new TestSessions(), options => options.KeepLoggerProviders = true);

        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<ILoggerProvider>(), x => x is ConsoleLoggerProvider);
    }

    [Fact]
    public void A_service_provider_built_in_a_test_logs_to_that_test_output()
    {
        var output = new RecordingOutput();
        using var provider = new ServiceCollection().AddTestOutputLogging(output).BuildServiceProvider();

        provider.GetRequiredService<ILogger<LoggerProviderTests>>().LogInformation("from a test-built provider");

        Assert.Contains(output.Lines, x => x.EndsWith("from a test-built provider", StringComparison.Ordinal));
    }

    internal static ILogger Logger(TestSessions sessions, HttpContext? httpContext)
    {
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        return new TestSessionLoggerProvider(sessions, accessor).CreateLogger("probe");
    }

    internal static DefaultHttpContext RequestUnder(Guid session)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[TestSessions.HeaderName] = session.ToString();

        return context;
    }
}
