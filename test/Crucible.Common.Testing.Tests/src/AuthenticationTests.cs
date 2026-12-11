// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using System.Net.Http.Headers;
using Crucible.Common.Testing;
using Crucible.Common.Testing.ProbeApi;
using Crucible.Common.Testing.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Crucible.Common.Testing.Tests;

public class AuthenticationTests(ProbeDatabase database, ProbeAppFactory factory) : ProbeTestBase(database, factory)
{
    [Fact]
    public async Task A_user_header_mints_the_subject_name_issuer_and_configured_scopes()
    {
        var user = Guid.NewGuid();

        var claims = await WhoAmI(ClientFor(user, "Probe User"));

        Assert.Contains(claims, x => x.Type == "sub" && x.Value == user.ToString());
        Assert.Contains(claims, x => x.Type == "name" && x.Value == "Probe User");
        Assert.Contains(claims, x => x.Type == "iss" && x.Value == ProbeAppFactory.Issuer);
        Assert.Contains(claims, x => x.Type == "scope" && x.Value == ProbeAppFactory.Scope);
    }

    [Fact]
    public async Task A_request_names_its_own_scopes_and_email()
    {
        var client = ClientFor(Guid.NewGuid(), name: null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add(TestAuthHandler.ScopeHeader, "one two");
        request.Headers.Add(TestAuthHandler.EmailHeader, "probe@example.test");

        var claims = await ReadAsync<List<ProbeClaim>>(await client.SendAsync(request, Ct));

        Assert.Equal(["one", "two"], claims.Where(x => x.Type == "scope").Select(x => x.Value));
        Assert.Contains(claims, x => x.Type == "email" && x.Value == "probe@example.test");
    }

    [Fact]
    public async Task Claim_headers_carry_other_token_claims_json_included()
    {
        var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add(TestAuthHandler.ClaimHeader, "client_id=probe-service");
        request.Headers.Add(TestAuthHandler.JsonClaimHeader, """realm_access={"roles":["admin"]}""");

        var claims = await ReadAsync<List<ProbeClaim>>(await client.SendAsync(request, Ct));

        Assert.DoesNotContain(claims, x => x.Type == "sub");
        Assert.Contains(claims, x => x.Type == "client_id" && x.Value == "probe-service");
        Assert.Contains(claims, x => x.Type == "realm_access" && x.ValueType == "JSON");
    }

    [Fact]
    public async Task A_request_with_no_identity_is_a_401()
    {
        await AssertStatus(HttpStatusCode.Unauthorized, await Client().GetAsync("/whoami", Ct));
    }

    [Fact]
    public async Task A_user_that_is_not_a_guid_is_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add(TestAuthHandler.UserHeader, "not-a-guid");

        await AssertStatus(HttpStatusCode.Unauthorized, await Client().SendAsync(request, Ct));
    }

    [Fact]
    public async Task The_user_is_read_from_a_bearer_token_when_the_host_opts_in()
    {
        var user = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.ToString());

        var claims = await ReadAsync<List<ProbeClaim>>(await Client().SendAsync(request, Ct));

        Assert.Contains(claims, x => x.Type == "sub" && x.Value == user.ToString());
    }

    [Fact]
    public async Task Replacing_the_bearer_handler_leaves_the_application_other_schemes_real()
    {
        await AssertStatus(HttpStatusCode.Unauthorized, await ClientFor(Guid.NewGuid(), null).GetAsync("/whoami/api-key", Ct));
    }

    private async Task<List<ProbeClaim>> WhoAmI(HttpClient client) =>
        await ReadAsync<List<ProbeClaim>>(await client.GetAsync("/whoami", Ct));
}

/// <summary>What <c>AddTestAuthentication</c> registers, on a bare service collection.</summary>
public class AuthenticationRegistrationTests
{
    [Fact]
    public async Task A_new_scheme_is_added_and_made_the_default()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddAuthentication("Bearer");

        services.AddTestAuthentication();

        await using var provider = services.BuildServiceProvider();
        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Equal(typeof(TestAuthHandler), (await schemes.GetSchemeAsync(TestAuthHandler.SchemeName))!.HandlerType);
        Assert.Equal(TestAuthHandler.SchemeName, (await schemes.GetDefaultAuthenticateSchemeAsync())!.Name);
        Assert.Equal(TestAuthHandler.SchemeName, (await schemes.GetDefaultChallengeSchemeAsync())!.Name);
    }

    [Theory]
    [InlineData(TestAuthHandler.ClaimHeader, "client_id=probe-service")]
    [InlineData(TestAuthHandler.JsonClaimHeader, """realm_access={"roles":["admin"]}""")]
    public async Task A_claim_header_fails_authentication_unless_the_host_turns_claim_headers_on(string header, string value)
    {
        var byDefault = await Authenticate(claimHeaders: null, header, value);
        var off = await Authenticate(claimHeaders: false, header, value);
        var on = await Authenticate(claimHeaders: true, header, value);

        Assert.False(byDefault.Succeeded);
        Assert.Contains("TestAuthenticationOptions.ClaimHeaders", byDefault.Failure!.Message, StringComparison.Ordinal);
        Assert.False(off.Succeeded);
        Assert.Contains("TestAuthenticationOptions.ClaimHeaders", off.Failure!.Message, StringComparison.Ordinal);
        Assert.True(on.Succeeded);
    }

    /// <param name="claimHeaders">Null registers with no options at all, as a host that never mentions them.</param>
    private static async Task<AuthenticateResult> Authenticate(bool? claimHeaders, string header, string value)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        if (claimHeaders is { } on)
        {
            services.AddTestAuthentication(options => options.ClaimHeaders = on);
        }
        else
        {
            services.AddTestAuthentication();
        }

        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers[TestAuthHandler.UserHeader] = Guid.NewGuid().ToString();
        context.Request.Headers[header] = value;

        return await context.AuthenticateAsync(TestAuthHandler.SchemeName);
    }
}
